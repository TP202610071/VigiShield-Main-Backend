using System.Net;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VigiShield.Application.Services;
using VigiShield.Common.Extensions;

namespace VigiShield.Controllers;

/// <summary>
/// Retransmisión en vivo sin IA por la VM de Oracle (ver <see cref="RelayOracle"/>).
///
/// nginx (sitio vigishield.app) expone estas rutas con los nombres que la app
/// ya usa con la VM de IA: <c>/ai/stream-token</c> → stream-token,
/// <c>/ai/en-vivo/&lt;clave&gt;</c> → en-vivo, y <c>/live/...</c> (HLS) se
/// autoriza con acceso-hls. MediaMTX consulta mediamtx-auth en cada conexión.
/// </summary>
[ApiController]
[Route("api/relay")]
public class RelayController(RelayOracleService relay, IConfiguration config) : ControllerBase
{
    private string Secreto => config["Jwt:Secret"] ?? throw new InvalidOperationException("Falta Jwt:Secret");

    /// <summary>Token corto para leer RTSP (la contraseña de la URL). Igual que /ai/stream-token de la VM de IA.</summary>
    [HttpGet("stream-token")]
    [Authorize]
    public IActionResult StreamToken()
    {
        var (token, exp) = RelayOracle.CrearToken(Secreto, DateTimeOffset.UtcNow);
        Response.Headers.CacheControl = "no-store";
        return Ok(new { token, exp });
    }

    /// <summary>
    /// Cómo debe verse la app para este usuario. Hogar en Oracle → hay grabaciones
    /// y no hay IA; y si además no es administrador, la app muestra el modo simple
    /// (Cámara, Grabaciones y Ajustes básicos), pensado para la familia.
    /// </summary>
    [HttpGet("perfil")]
    [Authorize]
    public IActionResult Perfil()
    {
        var oracle = RelayOracle.EsOracle(User.GetHouseholdId());
        Response.Headers.CacheControl = "no-store";
        return Ok(new
        {
            servidor = oracle ? "oracle" : "azure",
            grabaciones = oracle,
            soloVideo = oracle && !User.IsAdmin(),
        });
    }

    /// <summary>¿Alguien transmite esta cámara? Misma respuesta que /ai/en-vivo de la VM de IA.</summary>
    [HttpGet("en-vivo/{clave}")]
    [Authorize]
    public async Task<IActionResult> EnVivo(string clave, CancellationToken ct)
    {
        if (!PuedeVer(clave)) return NotFound(new { error = "Cámara no encontrada" });
        var vivo = await relay.EnVivoAsync(clave, ct);
        Response.Headers.CacheControl = "no-store";
        return vivo is null
            ? StatusCode(503, new { error = "Servidor de video sin respuesta" })
            : Ok(new { enVivo = vivo.Value });
    }

    /// <summary>
    /// auth_request de nginx para el HLS de /live/&lt;clave&gt;/…: JWT válido y
    /// la cámara es del hogar del usuario (o es administrador).
    /// </summary>
    [HttpGet("acceso-hls")]
    [Authorize]
    public IActionResult AccesoHls()
    {
        var clave = RelayOracle.ClaveDeUri(Request.Headers["X-Original-URI"].FirstOrDefault());
        return clave is not null && PuedeVer(clave) ? NoContent() : StatusCode(403);
    }

    /// <summary>
    /// authHTTP de MediaMTX. Solo atiende llamadas hechas desde la propia VM y
    /// sin pasar por nginx (que siempre agrega X-Forwarded-For): MediaMTX llama
    /// directo a 127.0.0.1:5000.
    /// </summary>
    [HttpPost("mediamtx-auth")]
    [AllowAnonymous]
    public IActionResult MediaMtxAuth([FromBody] SolicitudAuthMediaMtx req)
    {
        var remota = HttpContext.Connection.RemoteIpAddress;
        if (remota is null || !IPAddress.IsLoopback(remota.IsIPv4MappedToIPv6 ? remota.MapToIPv4() : remota)
            || Request.Headers.ContainsKey("X-Forwarded-For"))
            return NotFound();
        var ok = RelayOracle.PermitirMediaMtx(Secreto, req.Ip, req.Action, req.Path, req.Password, req.Token,
            DateTimeOffset.UtcNow);
        return ok ? Ok() : Unauthorized();
    }

    private bool PuedeVer(string clave)
    {
        var hogar = RelayOracle.HogarDeClave(clave);
        if (hogar is null) return false;
        return User.IsAdmin() || User.GetHouseholdId() == hogar.Value;
    }
}

/// <summary>Cuerpo que envía MediaMTX a authHTTPAddress (campos en minúsculas).</summary>
public sealed record SolicitudAuthMediaMtx(
    [property: JsonPropertyName("user")] string? User,
    [property: JsonPropertyName("password")] string? Password,
    [property: JsonPropertyName("token")] string? Token,
    [property: JsonPropertyName("ip")] string? Ip,
    [property: JsonPropertyName("action")] string? Action,
    [property: JsonPropertyName("path")] string? Path,
    [property: JsonPropertyName("protocol")] string? Protocol,
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("query")] string? Query);
