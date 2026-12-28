using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using VigiShield.Domain.Entities;

namespace VigiShield.Infrastructure.Persistence;

/// <summary>Hogares que retransmiten por la VM de Oracle. AppDbContext solo la aplica.</summary>
public class RetransmisionOracleConfiguracion : IEntityTypeConfiguration<RetransmisionOracle>
{
    public void Configure(EntityTypeBuilder<RetransmisionOracle> e)
    {
        e.ToTable("RetransmisionOracle");
        e.HasKey(x => x.HouseholdId);
        // Al borrar el hogar (borrado de cuenta) se va su fila.
        e.HasOne<Household>()
         .WithMany()
         .HasForeignKey(x => x.HouseholdId)
         .OnDelete(DeleteBehavior.Cascade);
    }
}
