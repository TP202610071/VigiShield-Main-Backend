using VigiShield.Application.Services;
using Xunit;

namespace VigiShield.Tests;

public class GrabacionesTests
{
    private static DateTime T(int h, int m, int s = 0) => new(2026, 12, 29, h, m, s, DateTimeKind.Utc);

    [Fact]
    public void Unir_junta_reconexiones_cortas_y_respeta_huecos_reales()
    {
        var tramos = GrabacionesService.Unir(
        [
            new(T(10, 0, 2), T(10, 30)),
            new(T(9, 0), T(10, 0)),          // desordenado
            new(T(10, 40), T(11, 0)),        // hueco de 10 min: queda aparte
            new(T(10, 50), T(10, 55)),       // contenido en el anterior
        ]);
        Assert.Equal(2, tramos.Count);
        Assert.Equal(new TramoGrabacionDto(T(9, 0), T(10, 30)), tramos[0]);
        Assert.Equal(new TramoGrabacionDto(T(10, 40), T(11, 0)), tramos[1]);
    }

    [Fact]
    public void Nombre_de_archivo_en_hora_de_Lima_y_sin_caracteres_raros()
    {
        var n = GrabacionesService.NombreArchivo("Sala / Entrada", T(19, 5, 9), T(19, 35));
        Assert.Equal("VigiShield_Sala___Entrada_2026-12-29_14-05-09_a_14-35-00.mp4", n);
    }

    [Fact]
    public void Rfc3339_siempre_en_UTC()
    {
        Assert.Equal("2026-12-29T10:00:00.000000Z", GrabacionesService.Rfc3339(T(10, 0)));
    }
}
