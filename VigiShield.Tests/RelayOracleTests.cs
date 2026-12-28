using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using VigiShield.Application.DTOs.Stream;
using VigiShield.Application.Services;
using Xunit;

namespace VigiShield.Tests;

/// <summary>
/// Retransmisión sin IA por Oracle. Todas en una clase: el estado de RelayOracle
/// es estático y xUnit corre en serie las pruebas de una misma clase. Cada prueba
/// usa hogares propios, así que las demás clases no se enteran.
/// </summary>
public class RelayOracleTests
{
    private const string Secreto = "secreto-de-prueba-con-mas-de-32-caracteres!!";
    private static readonly DateTimeOffset Ahora = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>()).Build();

    private static (Guid Hogar, string Clave) Poner(bool habilitado = true)
    {
        var hogar = Guid.NewGuid();
        var clave = Guid.NewGuid().ToString("N")[..12];
        RelayOracle.Publicar(new RelayOracle.Estado(new HashSet<Guid> { hogar },
            new Dictionary<string, Guid> { [clave] = hogar }), habilitado);
        return (hogar, clave);
    }

    private static CameraConfigDto Camara(string clave, bool ejemplo = false) => new(
        Guid.NewGuid(), "Entrada", true, "RtmpRelay", "192.168.1.82", 554, "11", null, false, clave,
        $"rtmp://ia.invalid:1935/live/{clave}", $"https://ia.invalid/{clave}/index.m3u8", null, true, null,
        $"rtsp://ia.invalid:8554/{clave}", IsSample: ejemplo);

    [Fact]
    public void El_token_vale_hasta_que_vence_y_no_se_puede_alterar()
    {
        var (token, exp) = RelayOracle.CrearToken(Secreto, Ahora);
        Assert.True(token.Length < 64, "debe caber en la contraseña de una URL RTSP");
        Assert.Equal(Ahora.Add(RelayOracle.VigenciaToken).ToUnixTimeSeconds(), exp);
        Assert.True(RelayOracle.TokenValido(Secreto, token, Ahora));
        Assert.True(RelayOracle.TokenValido(Secreto, token, Ahora.AddHours(11)));
        Assert.False(RelayOracle.TokenValido(Secreto, token, Ahora.AddHours(13)));
        Assert.False(RelayOracle.TokenValido("otro-secreto-distinto-con-mas-de-32-caracteres", token, Ahora));
        var alterado = $"{exp + 3600}{token[token.IndexOf('.')..]}";
        Assert.False(RelayOracle.TokenValido(Secreto, alterado, Ahora));
        Assert.False(RelayOracle.TokenValido(Secreto, null, Ahora));
        Assert.False(RelayOracle.TokenValido(Secreto, "basura", Ahora));
    }

    [Fact]
    public void MediaMtx_solo_deja_publicar_y_leer_camaras_de_hogares_en_Oracle()
    {
        var (_, clave) = Poner();
        var (token, _) = RelayOracle.CrearToken(Secreto, Ahora);
        const string casa = "190.12.34.56";

        Assert.True(RelayOracle.PermitirMediaMtx(Secreto, casa, "publish", clave, null, null, Ahora));
        Assert.False(RelayOracle.PermitirMediaMtx(Secreto, casa, "publish", "otraclave123", null, null, Ahora));
        Assert.True(RelayOracle.PermitirMediaMtx(Secreto, casa, "read", clave, token, null, Ahora));
        Assert.False(RelayOracle.PermitirMediaMtx(Secreto, casa, "read", clave, null, null, Ahora));
        Assert.False(RelayOracle.PermitirMediaMtx(Secreto, casa, "read", clave, "123.mala", null, Ahora));
        Assert.False(RelayOracle.PermitirMediaMtx(Secreto, casa, "api", clave, token, null, Ahora));
        Assert.False(RelayOracle.PermitirMediaMtx(Secreto, casa, "metrics", null, token, null, Ahora));
        // Desde la propia VM (nginx, backend, API) todo vale.
        Assert.True(RelayOracle.PermitirMediaMtx(Secreto, "127.0.0.1", "read", "lo-que-sea", null, null, Ahora));
        Assert.True(RelayOracle.PermitirMediaMtx(Secreto, "::1", "api", null, null, null, Ahora));
        Assert.True(RelayOracle.PermitirMediaMtx(Secreto, "::ffff:127.0.0.1", "publish", "x", null, null, Ahora));

        // Apagado: nada de fuera entra.
        RelayOracle.Publicar(RelayOracle.Actual, habilitado: false);
        Assert.False(RelayOracle.PermitirMediaMtx(Secreto, casa, "publish", clave, null, null, Ahora));
    }

    [Fact]
    public void Las_camaras_de_un_hogar_en_Oracle_reciben_las_URLs_de_Oracle()
    {
        var (hogar, clave) = Poner();
        var dto = RelayOracle.Ajustar(Camara(clave), hogar, Config);
        Assert.Equal($"https://vigishield.app/live/{clave}/index.m3u8", dto.HlsViewUrl);
        Assert.Equal($"rtsp://vigishield.app:8554/{clave}", dto.MediaMtxRtspUrl);
        Assert.Null(dto.RtmpPushUrl);
        Assert.Equal("oracle", dto.ServidorVideo);

        // Otro hogar, el video de ejemplo o la función apagada: intactos.
        var original = Camara(clave);
        Assert.Same(original, RelayOracle.Ajustar(original, Guid.NewGuid(), Config));
        var ejemplo = Camara(clave, ejemplo: true);
        Assert.Same(ejemplo, RelayOracle.Ajustar(ejemplo, hogar, Config));
        RelayOracle.Publicar(RelayOracle.Actual, habilitado: false);
        Assert.Same(original, RelayOracle.Ajustar(original, hogar, Config));
    }

    [Fact]
    public void El_HLS_de_nginx_se_reconoce_por_la_clave()
    {
        Assert.Equal("abc123", RelayOracle.ClaveDeUri("/live/abc123/index.m3u8"));
        Assert.Equal("abc123", RelayOracle.ClaveDeUri("/live/abc123/stream.m3u8?session=x"));
        Assert.Equal("abc123", RelayOracle.ClaveDeUri("/live/abc123"));
        Assert.Null(RelayOracle.ClaveDeUri("/live/../secreto"));
        Assert.Null(RelayOracle.ClaveDeUri("/otra/abc123/index.m3u8"));
        Assert.Null(RelayOracle.ClaveDeUri(null));
    }

    [Fact]
    public void WHIP_va_al_MediaMTX_local_solo_si_es_loopback()
    {
        var (hogar, _) = Poner();
        Assert.Equal(new Uri("http://127.0.0.1:8889/"), RelayOracle.DestinoWhip(hogar, Config));
        Assert.Null(RelayOracle.DestinoWhip(Guid.NewGuid(), Config));
        var afuera = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["RelayOracle:WhipUrl"] = "http://evil.invalid/" }).Build();
        Assert.Null(RelayOracle.DestinoWhip(hogar, afuera));
    }

    [Fact]
    public async Task El_celular_de_un_hogar_en_Oracle_publica_en_el_MediaMTX_local()
    {
        await using var f = new PublishTests.Fixture();
        RelayOracle.Publicar(new RelayOracle.Estado(new HashSet<Guid> { f.Home },
            new Dictionary<string, Guid> { ["abcdef123456"] = f.Home }), true);
        f.Http.Respond = _ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Created)
            { Content = new StringContent("v=0\r\ns=answer\r\n", Encoding.UTF8, "application/sdp") };
            r.Headers.Location = new Uri("/abcdef123456/whip/sesion", UriKind.Relative);
            return r;
        };
        const string oferta = "v=0\r\ns=offer\r\nm=video 9 UDP/TLS/RTP/SAVPF 96\r\na=sendonly\r\n";
        var res = await f.Service.PublishAsync(f.Home, f.Camera, oferta);
        Assert.Equal("v=0\r\ns=answer\r\n", res.Sdp);
        Assert.Equal("http://127.0.0.1:8889/abcdef123456/whip", f.Http.Requests[0].Url);
        await f.Service.DeleteAsync(f.Home, f.Camera, res.SessionId);
        Assert.Equal("http://127.0.0.1:8889/abcdef123456/whip/sesion", f.Http.Requests[1].Url);
    }
}
