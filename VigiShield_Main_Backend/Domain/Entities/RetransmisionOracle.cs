namespace VigiShield.Domain.Entities;

/// <summary>
/// Hogar cuyo video en vivo pasa por el servidor de video del backend (VM de
/// Oracle) en lugar de la VM de IA (Azure). Ahí solo se retransmite: no hay
/// análisis de IA, eventos ni alertas automáticas.
///
/// Un hogar sin fila sigue usando la VM de IA, como siempre. La activa o la
/// quita un administrador; el límite de hogares protege la VM, que es pequeña.
/// </summary>
public class RetransmisionOracle
{
    public Guid HouseholdId { get; set; }
    public DateTime HabilitadaEn { get; set; } = DateTime.UtcNow;
    public Guid? HabilitadaPor { get; set; }
}
