using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using VigiShield.Application.Services;
using VigiShield.Common.Extensions;
using VigiShield.Common.Security;

namespace VigiShield.Controllers;

/// <summary>
/// Qué hogares ven su video por la VM de Oracle (solo retransmisión, sin IA) y
/// cuáles por la VM de IA. Lo usan el panel (sección «Servidor de video») y la
/// pantalla de administración de la app. Solo rol Admin.
/// </summary>
[ApiController]
[Route("api/admin/retransmision")]
[Authorize]
[SoloAdmin]
public class AdminRetransmisionController(RelayOracleService relay) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<RelayResumenDto>> Resumen(CancellationToken ct) =>
        Ok(await relay.ResumenAsync(ct));

    [HttpPut("{hogarId:guid}")]
    public async Task<ActionResult<RelayResumenDto>> Cambiar(Guid hogarId, [FromBody] CambiarServidorRequest req,
        CancellationToken ct)
    {
        await relay.CambiarAsync(hogarId, req.Servidor, User.GetUserId(), ct);
        return Ok(await relay.ResumenAsync(ct));
    }
}

public sealed record CambiarServidorRequest(string Servidor);
