using System.Net;
using System.Security.Cryptography;
using System.Text;
using VigiShield.Application.DTOs.Stream;

namespace VigiShield.Application.Services;

/// <summary>
/// Retransmisión en vivo sin IA por el servidor de video de la VM de Oracle.
///
/// Por qué existe: la VM de IA (Azure) cuesta créditos y hoy está apagada,
/// pero ver la cámara en vivo no necesita IA, solo reenviar el video, y eso
/// es liviano. Para los hogares que un administrador elige, el backend
/// entrega URLs de un MediaMTX que corre en la misma VM de Oracle; el resto
/// sigue con la VM de IA, sin ningún cambio.
///
/// Esta clase guarda el estado vigente (qué hogares y qué claves de cámara van
/// por Oracle) y las reglas, todas puras para poder probarlas. El estado lo
/// carga <see cref="RelayOracleService"/> desde la base de datos. Es estático
/// para no cambiar los constructores de CameraService ni WhipPublishService:
/// mientras ningún hogar esté en Oracle, nada de lo existente cambia.
///
/// La app arma sus llamadas a partir del host de <c>hlsViewUrl</c>
/// (<c>https://host/ai/stream-token</c>, <c>/ai/en-vivo/clave</c>…), así que
/// con apuntar ese host a Oracle y que nginx responda esas rutas, incluso los
/// builds ya instalados ven el video.
/// </summary>
public static class RelayOracle
{
    public const string Servidor = "oracle";

    /// <summary>Configuración vigente (sección <c>RelayOracle</c>).</summary>
    public sealed record Opciones(
        bool Habilitado,
        string HlsBaseUrl,
        string RtspHost,
        int RtspPort,
        string ApiUrl,
        string WhipUrl,
        int MaxHogares)
    {
        public static Opciones Desde(IConfiguration c) => new(
            // Encendido salvo que se apague a propósito: sin hogares elegidos no cambia nada.
            Habilitado: !bool.TryParse(c["RelayOracle:Habilitado"], out var h) || h,
            HlsBaseUrl: (c["RelayOracle:HlsBaseUrl"] ?? "https://vigishield.app/live").TrimEnd('/'),
            RtspHost: c["RelayOracle:RtspHost"] ?? "vigishield.app",
            RtspPort: int.TryParse(c["RelayOracle:RtspPort"], out var p) && p is > 0 and < 65536 ? p : 8554,
            ApiUrl: (c["RelayOracle:ApiUrl"] ?? "http://127.0.0.1:9998").TrimEnd('/'),
            WhipUrl: c["RelayOracle:WhipUrl"] ?? "http://127.0.0.1:8889/",
            MaxHogares: int.TryParse(c["RelayOracle:MaxHogares"], out var m) && m >= 0 ? m : 3);
    }

    /// <summary>Hogares en Oracle y, por cada clave de cámara de esos hogares, su hogar.</summary>
    public sealed record Estado(IReadOnlySet<Guid> Hogares, IReadOnlyDictionary<string, Guid> Claves)
    {
        public static readonly Estado Vacio = new(new HashSet<Guid>(), new Dictionary<string, Guid>());
    }

    private static volatile Estado _estado = Estado.Vacio;
    private static volatile bool _habilitado;

    public static Estado Actual => _estado;
    public static bool Habilitado => _habilitado;

    public static void Publicar(Estado estado, bool habilitado)
    {
        _estado = estado;
        _habilitado = habilitado;
    }

    /// <summary>¿El video de este hogar va por Oracle? Falso si la función está apagada.</summary>
    public static bool EsOracle(Guid householdId) => _habilitado && _estado.Hogares.Contains(householdId);

    /// <summary>Hogar dueño de la clave, si la clave es de una cámara que va por Oracle.</summary>
    public static Guid? HogarDeClave(string? clave) =>
        _habilitado && clave is not null && _estado.Claves.TryGetValue(clave, out var h) ? h : null;

    // ── URLs que ve la app ────────────────────────────────────────────────────

    /// <summary>
    /// Cambia las URLs de video de la cámara a las de Oracle si su hogar va por
    /// Oracle; si no, la devuelve tal cual. El video de ejemplo y las URLs HLS
    /// propias del usuario no se tocan (no salen de MediaMTX).
    /// </summary>
    public static CameraConfigDto Ajustar(CameraConfigDto dto, Guid householdId, IConfiguration config)
    {
        if (!EsOracle(householdId) || dto.IsSample || string.IsNullOrEmpty(dto.StreamKey)) return dto;
        return AjustarCon(dto, Opciones.Desde(config));
    }

    public static CameraConfigDto AjustarCon(CameraConfigDto dto, Opciones o) => dto with
    {
        HlsViewUrl = $"{o.HlsBaseUrl}/{dto.StreamKey}/index.m3u8",
        MediaMtxRtspUrl = $"rtsp://{o.RtspHost}:{o.RtspPort}/{dto.StreamKey}",
        // RTMP está apagado en el MediaMTX de Oracle: el relay de casa empuja por RTSP.
        RtmpPushUrl = null,
        ServidorVideo = Servidor,
    };

    /// <summary>Destino WHIP local para la cámara-teléfono de un hogar en Oracle, o null.</summary>
    public static Uri? DestinoWhip(Guid householdId, IConfiguration config)
    {
        if (!EsOracle(householdId)) return null;
        return Uri.TryCreate(Opciones.Desde(config).WhipUrl, UriKind.Absolute, out var u)
               && u.IsLoopback && u.AbsolutePath.EndsWith('/') ? u : null;
    }

    // ── Token corto para leer RTSP ────────────────────────────────────────────
    // ffmpeg/libmpv recortan la contraseña de una URL RTSP a ~120 caracteres:
    // un JWT completo no entra. Mismo formato que el de la VM de IA
    // ("<exp>.<firma>"), así la app no distingue de dónde viene.

    public static readonly TimeSpan VigenciaToken = TimeSpan.FromHours(12);

    private static byte[] Llave(string secreto) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("vigishield-relay-oracle|" + secreto));

    private static string Firma(string secreto, long exp)
    {
        var mac = HMACSHA256.HashData(Llave(secreto), Encoding.UTF8.GetBytes(exp.ToString()));
        return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_')[..27];
    }

    public static (string Token, long Exp) CrearToken(string secreto, DateTimeOffset ahora)
    {
        var exp = (ahora + VigenciaToken).ToUnixTimeSeconds();
        return ($"{exp}.{Firma(secreto, exp)}", exp);
    }

    public static bool TokenValido(string secreto, string? token, DateTimeOffset ahora)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 64) return false;
        var punto = token.IndexOf('.');
        if (punto <= 0 || !long.TryParse(token.AsSpan(0, punto), out var exp)) return false;
        if (exp < ahora.ToUnixTimeSeconds() || exp > (ahora + VigenciaToken + TimeSpan.FromMinutes(5)).ToUnixTimeSeconds())
            return false;
        var esperada = Encoding.UTF8.GetBytes(Firma(secreto, exp));
        var recibida = Encoding.UTF8.GetBytes(token[(punto + 1)..]);
        return CryptographicOperations.FixedTimeEquals(esperada, recibida);
    }

    // ── Quién puede publicar o leer en el MediaMTX de Oracle ─────────────────

    public static bool EsLocal(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var a)) return false;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return IPAddress.IsLoopback(a);
    }

    /// <summary>
    /// Respuesta a la consulta de autenticación de MediaMTX (authHTTP).
    /// <list type="bullet">
    /// <item>Desde la propia VM (nginx, el backend, la API): todo.</item>
    /// <item>api, metrics, pprof desde fuera: nunca.</item>
    /// <item>Solo claves de cámaras de hogares en Oracle: así nadie usa la VM para otra cosa.</item>
    /// <item>publish: el relay de casa empuja con la URL sin contraseña, como en la VM de IA.</item>
    /// <item>read/playback: con el token corto en la contraseña.</item>
    /// </list>
    /// </summary>
    public static bool PermitirMediaMtx(string secreto, string? ip, string? accion, string? path,
        string? password, string? token, DateTimeOffset ahora)
    {
        if (EsLocal(ip)) return true;
        if (accion is null or "api" or "metrics" or "pprof") return false;
        if (HogarDeClave(path) is null) return false;
        return accion switch
        {
            "publish" => true,
            "read" or "playback" => TokenValido(secreto, password, ahora) || TokenValido(secreto, token, ahora),
            _ => false,
        };
    }

    /// <summary>Clave de cámara de una URI HLS de nginx: <c>/live/&lt;clave&gt;/...</c>.</summary>
    public static string? ClaveDeUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        var ruta = uri.Split('?', 2)[0];
        const string prefijo = "/live/";
        if (!ruta.StartsWith(prefijo, StringComparison.Ordinal)) return null;
        var resto = ruta[prefijo.Length..];
        var fin = resto.IndexOf('/');
        var clave = fin < 0 ? resto : resto[..fin];
        return clave.Length is > 0 and <= 64 && clave.All(char.IsAsciiLetterOrDigit) ? clave : null;
    }
}
