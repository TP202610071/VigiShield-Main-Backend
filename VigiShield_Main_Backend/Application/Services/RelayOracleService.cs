using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VigiShield.Common.Exceptions;
using VigiShield.Domain.Entities;
using VigiShield.Domain.Enums;
using VigiShield.Infrastructure.Persistence;

namespace VigiShield.Application.Services;

public sealed record RelayCamaraDto(Guid Id, string Nombre, string Modo, string? StreamKey, bool Activa,
    bool EnVivo, int Lectores);

public sealed record RelayHogarDto(Guid HogarId, string? Dueno, string? Correo, string Servidor,
    DateTime? HabilitadaEn, int Miembros, List<RelayCamaraDto> Camaras);

public sealed record RelayPathDto(string Clave, bool Listo, int Lectores, long BytesRecibidos, long BytesEnviados,
    string? Fuente);

public sealed record RelayResumenDto(bool Habilitado, int MaxHogares, int HogaresOracle, bool ServidorVideoResponde,
    List<RelayPathDto> Transmisiones, List<RelayHogarDto> Hogares);

/// <summary>
/// Carga desde la BD qué hogares retransmiten por Oracle (cada 30 s y al
/// cambiar algo) y consulta el MediaMTX local. El estado queda en
/// <see cref="RelayOracle"/>. Singleton y servicio en segundo plano.
/// </summary>
public sealed class RelayOracleService(IServiceScopeFactory scopes, IConfiguration config,
    IHttpClientFactory http, ILogger<RelayOracleService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _cargando = new(1, 1);

    public RelayOracle.Opciones Opciones => RelayOracle.Opciones.Desde(config);

    public async Task RecargarAsync(CancellationToken ct = default)
    {
        await _cargando.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var hogares = (await db.Set<RetransmisionOracle>().AsNoTracking()
                .Select(r => r.HouseholdId).ToListAsync(ct)).ToHashSet();
            var claves = hogares.Count == 0
                ? new Dictionary<string, Guid>()
                : (await db.CameraConfigs.AsNoTracking()
                    .Where(c => hogares.Contains(c.HouseholdId) && !c.IsSample && c.StreamKey != null)
                    .Select(c => new { c.StreamKey, c.HouseholdId }).ToListAsync(ct))
                  .Where(c => c.StreamKey != "demo")
                  .GroupBy(c => c.StreamKey!)
                  .ToDictionary(g => g.Key, g => g.First().HouseholdId);
            RelayOracle.Publicar(new RelayOracle.Estado(hogares, claves), Opciones.Habilitado);
        }
        finally { _cargando.Release(); }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Primera carga antes de atender peticiones: así ninguna cámara de un
        // hogar en Oracle sale con las URLs de la VM de IA al arrancar.
        try { await RecargarAsync(cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Retransmisión Oracle: no se pudo cargar al arrancar: {Mensaje}", ex.Message);
        }
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Cada 30 s: recoge cámaras nuevas o borradas de los hogares en Oracle.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await RecargarAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Retransmisión Oracle: recarga fallida: {Mensaje}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    // ── MediaMTX local ────────────────────────────────────────────────────────

    /// <summary>Transmisiones activas en el MediaMTX de Oracle, o null si no responde.</summary>
    public async Task<List<RelayPathDto>?> TransmisionesAsync(CancellationToken ct = default)
    {
        try
        {
            var cliente = http.CreateClient("mediamtx");
            using var resp = await cliente.GetAsync($"{Opciones.ApiUrl}/v3/paths/list?itemsPerPage=200", ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var lista = new List<RelayPathDto>();
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var p in items.EnumerateArray())
                    lista.Add(new RelayPathDto(
                        p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        p.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True,
                        p.TryGetProperty("readers", out var l) && l.ValueKind == JsonValueKind.Array ? l.GetArrayLength() : 0,
                        p.TryGetProperty("bytesReceived", out var br) && br.TryGetInt64(out var vbr) ? vbr : 0,
                        p.TryGetProperty("bytesSent", out var bs) && bs.TryGetInt64(out var vbs) ? vbs : 0,
                        p.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.Object
                            && s.TryGetProperty("type", out var t) ? t.GetString() : null));
            return lista;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>true/false si alguien publica la clave; null si el servidor de video no respondió.</summary>
    public async Task<bool?> EnVivoAsync(string clave, CancellationToken ct = default)
    {
        try
        {
            var cliente = http.CreateClient("mediamtx");
            using var resp = await cliente.GetAsync($"{Opciones.ApiUrl}/v3/paths/get/{Uri.EscapeDataString(clave)}", ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    // ── Administración ────────────────────────────────────────────────────────

    public async Task<RelayResumenDto> ResumenAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var oracle = await db.Set<RetransmisionOracle>().AsNoTracking().ToDictionaryAsync(r => r.HouseholdId, ct);
        var hogares = await db.Households.AsNoTracking().Select(h => new { h.Id, h.PrimaryUserId }).ToListAsync(ct);
        var usuarios = await db.Users.AsNoTracking()
            .Select(u => new { u.Id, u.Name, u.Email, u.HouseholdId, u.CreatedAt }).ToListAsync(ct);
        var camaras = await db.CameraConfigs.AsNoTracking().Where(c => !c.IsSample)
            .Select(c => new { c.Id, c.Name, c.HouseholdId, c.StreamMode, c.StreamKey, c.IsActive, c.CreatedAt })
            .ToListAsync(ct);
        var transmisiones = await TransmisionesAsync(ct);
        var porClave = (transmisiones ?? []).ToDictionary(t => t.Clave);

        var lista = hogares.Select(h =>
        {
            var miembros = usuarios.Where(u => u.HouseholdId == h.Id).ToList();
            var dueno = miembros.FirstOrDefault(u => u.Id == h.PrimaryUserId)
                        ?? miembros.OrderBy(u => u.CreatedAt).FirstOrDefault();
            var esOracle = oracle.TryGetValue(h.Id, out var fila);
            var cams = camaras.Where(c => c.HouseholdId == h.Id).OrderBy(c => c.CreatedAt).Select(c =>
            {
                var t = esOracle && c.StreamKey is not null ? porClave.GetValueOrDefault(c.StreamKey) : null;
                return new RelayCamaraDto(c.Id, c.Name, c.StreamMode.ToString(), c.StreamKey, c.IsActive,
                    t?.Listo ?? false, t?.Lectores ?? 0);
            }).ToList();
            return new RelayHogarDto(h.Id, dueno?.Name, dueno?.Email, esOracle ? RelayOracle.Servidor : "azure",
                fila?.HabilitadaEn, miembros.Count, cams);
        })
        .Where(h => h.Correo is not null)
        .OrderByDescending(h => h.Servidor == RelayOracle.Servidor)
        .ThenBy(h => h.Correo)
        .ToList();

        return new RelayResumenDto(Opciones.Habilitado, Opciones.MaxHogares, oracle.Count,
            transmisiones is not null, transmisiones ?? [], lista);
    }

    /// <summary>Pasa un hogar a Oracle (<paramref name="servidor"/> = "oracle") o lo devuelve a la VM de IA ("azure").</summary>
    public async Task CambiarAsync(Guid hogarId, string servidor, Guid adminId, CancellationToken ct = default)
    {
        var aOracle = servidor?.Trim().ToLowerInvariant() switch
        {
            RelayOracle.Servidor => true,
            "azure" => false,
            _ => throw new AppException("Servidor inválido. Usa 'oracle' o 'azure'."),
        };
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (!await db.Households.AnyAsync(h => h.Id == hogarId, ct))
            throw AppException.NotFound("Hogar no encontrado");
        var fila = await db.Set<RetransmisionOracle>().FirstOrDefaultAsync(r => r.HouseholdId == hogarId, ct);
        if (aOracle && fila is null)
        {
            var max = Opciones.MaxHogares;
            if (await db.Set<RetransmisionOracle>().CountAsync(ct) >= max)
                throw new AppException(
                    $"Ya hay {max} hogar(es) en Oracle, el máximo para no saturar la VM. Quita uno o sube RelayOracle:MaxHogares.");
            db.Add(new RetransmisionOracle { HouseholdId = hogarId, HabilitadaPor = adminId });
        }
        else if (!aOracle && fila is not null)
        {
            db.Remove(fila);
        }
        await db.SaveChangesAsync(ct);
        await RecargarAsync(ct);
        logger.LogInformation("Retransmisión: hogar {Hogar} → {Servidor} (admin {Admin})", hogarId,
            aOracle ? "oracle" : "azure", adminId);
    }

    /// <summary>Modos de cámara que puede retransmitir Oracle (empujan el video: no se tira de la cámara).</summary>
    public static bool ModoCompatible(StreamMode modo) => modo is StreamMode.RtmpRelay or StreamMode.MobileWebRtc;
}
