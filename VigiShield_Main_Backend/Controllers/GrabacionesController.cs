using System.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VigiShield.Application.Services;
using VigiShield.Common.Extensions;

namespace VigiShield.Controllers;

/// <summary>
/// Grabaciones 24/7 de las cámaras de hogares en Oracle (ver <see cref="GrabacionesService"/>).
///
/// nginx (sitio vigishield.app) expone:
/// <list type="bullet">
/// <item><c>/grabaciones/api/...</c> → estas rutas (las descargas no pasan por Cloudflare);</item>
/// <item><c>/grabaciones/video?path=&amp;start=&amp;duration=</c> → el servidor de
/// reproducción de MediaMTX, autorizado con <see cref="Acceso"/>.</item>
/// </list>
/// </summary>
[ApiController]
[Route("api/grabaciones")]
[Authorize]
public class GrabacionesController(GrabacionesService grabaciones) : ControllerBase
{
    /// <summary>Tramos grabados de una cámara (UTC). Sin rango: todo lo que hay (hasta 14 días).</summary>
    [HttpGet("{camaraId:guid}/lista")]
    public async Task<IActionResult> Lista(Guid camaraId, [FromQuery] DateTime? desde, [FromQuery] DateTime? hasta,
        CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await grabaciones.ListarAsync(camaraId, User.GetHouseholdId(), User.IsAdmin(), desde, hasta, ct));
    }

    /// <summary>MP4 del fragmento [inicio, fin] (máx. 2 h), listo para la galería.</summary>
    [HttpGet("{camaraId:guid}/descargar")]
    public async Task<IActionResult> Descargar(Guid camaraId, [FromQuery] DateTime inicio, [FromQuery] DateTime fin,
        CancellationToken ct)
    {
        var (archivo, nombre) = await grabaciones.DescargarAsync(camaraId, User.GetHouseholdId(), User.IsAdmin(),
            inicio, fin, ct);
        return File(archivo, "video/mp4", nombre, enableRangeProcessing: true);
    }

    /// <summary>auth_request de nginx para /grabaciones/video: la clave (?path=) es de una cámara del hogar.</summary>
    [HttpGet("acceso")]
    public async Task<IActionResult> Acceso(CancellationToken ct)
    {
        var uri = Request.Headers["X-Original-URI"].FirstOrDefault();
        var q = uri?.IndexOf('?') ?? -1;
        var clave = q < 0 ? null : HttpUtility.ParseQueryString(uri![(q + 1)..])["path"];
        return await grabaciones.PuedeVerClaveAsync(clave, User.GetHouseholdId(), User.IsAdmin(), ct)
            ? NoContent()
            : StatusCode(403);
    }
}
