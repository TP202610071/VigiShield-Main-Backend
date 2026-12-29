using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VigiShield.Common.Exceptions;
using VigiShield.Infrastructure.Persistence;

namespace VigiShield.Application.Services;

/// <summary>Un tramo continuo de grabación (UTC).</summary>
public sealed record TramoGrabacionDto(DateTime Inicio, DateTime Fin);

public sealed record ListaGrabacionesDto(Guid CamaraId, string Camara, string Clave, DateTime? Primera,
    DateTime? Ultima, List<TramoGrabacionDto> Tramos);

/// <summary>
/// Grabación 24/7 de las cámaras de hogares en Oracle. Graba el MediaMTX de la
/// VM (<c>vigishield-relay</c>, <c>record: true</c>) en /srv/grabaciones; aquí
/// solo se consulta su servidor de reproducción (127.0.0.1:9996):
/// <list type="bullet">
/// <item><c>/list?path=</c> → los tramos grabados;</item>
/// <item><c>/get?path=&amp;start=&amp;duration=</c> → el video (nginx lo sirve
/// directo en /grabaciones/video tras <see cref="PuedeVerClaveAsync"/>);</item>
/// <item>descargar: <c>/get</c> pasado por ffmpeg para que el audio de la cámara
/// (G.711, guardado como PCM) quede en AAC y la galería del teléfono lo abra.</item>
/// </list>
/// </summary>
public sealed class GrabacionesService(AppDbContext db, IHttpClientFactory http, IConfiguration config,
    ILogger<GrabacionesService> logger)
{
    /// <summary>Lo más largo que se puede descargar de una vez (≈ 0,5–1 GB).</summary>
    public static readonly TimeSpan MaxDescarga = TimeSpan.FromHours(2);

    /// <summary>Huecos menores a esto se unen (reconexiones del relay de casa).</summary>
    public static readonly TimeSpan HuecoTolerado = TimeSpan.FromSeconds(3);

    // Una descarga a la vez: la VM tiene 1/8 de CPU y 1 GB de RAM.
    private static readonly SemaphoreSlim UnaDescarga = new(1, 1);

    private string PlaybackUrl => (config["RelayOracle:PlaybackUrl"] ?? "http://127.0.0.1:9996").TrimEnd('/');
    private string Ffmpeg => config["RelayOracle:Ffmpeg"] ?? "ffmpeg";

    /// <summary>Cámara (id, nombre, clave) si el usuario puede verla; si no, 404.</summary>
    private async Task<(Guid Id, string Nombre, string Clave)> CamaraAsync(Guid camaraId, Guid hogar, bool admin,
        CancellationToken ct)
    {
        var cam = await db.CameraConfigs.AsNoTracking()
            .Where(c => c.Id == camaraId && !c.IsSample)
            .Select(c => new { c.Id, c.Name, c.StreamKey, c.HouseholdId })
            .FirstOrDefaultAsync(ct);
        if (cam is null || string.IsNullOrEmpty(cam.StreamKey) || (!admin && cam.HouseholdId != hogar))
            throw AppException.NotFound("Cámara no encontrada");
        return (cam.Id, cam.Name, cam.StreamKey);
    }

    /// <summary>¿La clave es de una cámara del hogar (o es admin)? Para el auth_request de nginx.</summary>
    public async Task<bool> PuedeVerClaveAsync(string? clave, Guid hogar, bool admin, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(clave)) return false;
        var dueno = await db.CameraConfigs.AsNoTracking()
            .Where(c => c.StreamKey == clave && !c.IsSample)
            .Select(c => (Guid?)c.HouseholdId)
            .FirstOrDefaultAsync(ct);
        return dueno is not null && (admin || dueno == hogar);
    }

    public async Task<ListaGrabacionesDto> ListarAsync(Guid camaraId, Guid hogar, bool admin, DateTime? desde,
        DateTime? hasta, CancellationToken ct)
    {
        var cam = await CamaraAsync(camaraId, hogar, admin, ct);
        var url = $"{PlaybackUrl}/list?path={Uri.EscapeDataString(cam.Clave)}";
        if (desde is not null) url += $"&start={Uri.EscapeDataString(Rfc3339(desde.Value))}";
        if (hasta is not null) url += $"&end={Uri.EscapeDataString(Rfc3339(hasta.Value))}";

        List<TramoGrabacionDto> tramos = [];
        try
        {
            var cliente = http.CreateClient("mediamtx");
            using var resp = await cliente.GetAsync(url, ct);
            // 404 = esa cámara todavía no tiene grabaciones.
            if (resp.IsSuccessStatusCode)
            {
                await using var cuerpo = await resp.Content.ReadAsStreamAsync(ct);
                using var json = await JsonDocument.ParseAsync(cuerpo, cancellationToken: ct);
                foreach (var s in json.RootElement.EnumerateArray())
                {
                    var inicio = s.GetProperty("start").GetDateTime().ToUniversalTime();
                    var dur = s.GetProperty("duration").GetDouble();
                    tramos.Add(new TramoGrabacionDto(inicio, inicio.AddSeconds(dur)));
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(e, "Grabaciones: el servidor de reproducción no respondió");
            throw new AppException("El servidor de grabaciones no responde", 503);
        }

        var unidos = Unir(tramos);
        return new ListaGrabacionesDto(cam.Id, cam.Nombre, cam.Clave, unidos.FirstOrDefault()?.Inicio,
            unidos.LastOrDefault()?.Fin, unidos);
    }

    /// <summary>Ordena y une los tramos separados por huecos pequeños.</summary>
    public static List<TramoGrabacionDto> Unir(IEnumerable<TramoGrabacionDto> tramos)
    {
        var res = new List<TramoGrabacionDto>();
        foreach (var t in tramos.OrderBy(t => t.Inicio))
        {
            if (res.Count > 0 && t.Inicio - res[^1].Fin <= HuecoTolerado)
            {
                if (t.Fin > res[^1].Fin) res[^1] = res[^1] with { Fin = t.Fin };
            }
            else res.Add(t);
        }
        return res;
    }

    /// <summary>
    /// Arma un MP4 (video tal cual, audio en AAC, con faststart) del tramo pedido
    /// en un archivo temporal que se borra al cerrarlo. 409 si ya hay otra descarga.
    /// </summary>
    public async Task<(FileStream Archivo, string Nombre)> DescargarAsync(Guid camaraId, Guid hogar, bool admin,
        DateTime inicio, DateTime fin, CancellationToken ct)
    {
        inicio = inicio.ToUniversalTime();
        fin = fin.ToUniversalTime();
        var dur = fin - inicio;
        if (dur < TimeSpan.FromSeconds(1)) throw new AppException("El fragmento es demasiado corto", 400);
        if (dur > MaxDescarga) throw new AppException("Se puede guardar hasta 2 horas de una vez", 400);
        var cam = await CamaraAsync(camaraId, hogar, admin, ct);

        if (!await UnaDescarga.WaitAsync(0, ct))
            throw AppException.Conflict("Ya se está preparando otra descarga. Intenta en un momento.");
        var tmp = Path.Combine(Path.GetTempPath(), $"vs-grabacion-{Guid.NewGuid():N}.mp4");
        try
        {
            var origen = $"{PlaybackUrl}/get?path={Uri.EscapeDataString(cam.Clave)}" +
                         $"&start={Uri.EscapeDataString(Rfc3339(inicio))}" +
                         $"&duration={dur.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}&format=fmp4";
            var psi = new ProcessStartInfo(Ffmpeg)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            foreach (var a in new[]
                     {
                         "-nostdin", "-hide_banner", "-loglevel", "error", "-i", origen,
                         "-map", "0:v:0", "-map", "0:a:0?", "-c:v", "copy", "-c:a", "aac", "-b:a", "48k",
                         "-movflags", "+faststart", "-f", "mp4", "-y", tmp,
                     })
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi) ?? throw new AppException("No se pudo preparar el video", 500);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            _ = proc.StandardOutput.ReadToEndAsync(ct);
            using var limite = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limite.CancelAfter(TimeSpan.FromMinutes(10));
            try { await proc.WaitForExitAsync(limite.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { /* ya terminó */ }
                throw;
            }
            var err = await errTask;
            if (proc.ExitCode != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
            {
                logger.LogWarning("Grabaciones: ffmpeg salió con {Codigo}: {Error}", proc.ExitCode,
                    err.Length > 500 ? err[..500] : err);
                throw AppException.NotFound("No hay grabación en ese rango");
            }

            var archivo = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                64 * 1024, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            return (archivo, NombreArchivo(cam.Nombre, inicio, fin));
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* nada que borrar */ }
            throw;
        }
        finally
        {
            UnaDescarga.Release();
        }
    }

    public static string NombreArchivo(string camara, DateTime inicioUtc, DateTime finUtc)
    {
        var tz = ZonaLima();
        var a = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(inicioUtc, DateTimeKind.Utc), tz);
        var b = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(finUtc, DateTimeKind.Utc), tz);
        var limpio = new string(camara.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray()).Trim('_');
        if (limpio.Length == 0) limpio = "camara";
        return $"VigiShield_{limpio}_{a:yyyy-MM-dd_HH-mm-ss}_a_{b:HH-mm-ss}.mp4";
    }

    private static TimeZoneInfo ZonaLima()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Lima"); }
        catch { return TimeZoneInfo.CreateCustomTimeZone("Lima", TimeSpan.FromHours(-5), "Lima", "Lima"); }
    }

    public static string Rfc3339(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}
