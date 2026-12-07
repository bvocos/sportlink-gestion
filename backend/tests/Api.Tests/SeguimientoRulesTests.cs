using Api.Features.Presupuestos;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Regla pura de recontactos a los 7 y 20 días (SeguimientoRules.Evaluar).</summary>
public sealed class SeguimientoRulesTests
{
    private static readonly DateOnly F = new(2026, 11, 1); // fecha del presupuesto
    private static DateOnly D(int dias) => F.AddDays(dias);
    private static ContactoSeguimiento C(int dia, TipoEstadoSeguimiento tipo = TipoEstadoSeguimiento.Abierto, int? proximo = null) =>
        new(D(dia), tipo, proximo is { } p ? D(p) : null);

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public void AntesDelDia7_NoEstaPendiente(int hoy) =>
        Assert.False(SeguimientoRules.Evaluar(F, [], D(hoy)).Pendiente);

    [Fact]
    public void Dia7_SinContactos_Pendiente7_SinAtraso()
    {
        var r = SeguimientoRules.Evaluar(F, [], D(7));
        Assert.True(r.Pendiente); Assert.Equal(MotivoRecontacto.SieteDias, r.Motivo); Assert.Equal(D(7), r.Vencimiento);
        Assert.Equal(0, r.Atraso); Assert.False(r.Atrasado);
    }

    [Theory]
    [InlineData(10, 3, false)] // 3 días: todavía no atrasado (umbral > 3)
    [InlineData(11, 4, true)]
    [InlineData(19, 12, true)]
    public void Dia7_Atraso(int hoy, int atraso, bool atrasado)
    {
        var r = SeguimientoRules.Evaluar(F, [], D(hoy));
        Assert.Equal(MotivoRecontacto.SieteDias, r.Motivo); Assert.Equal(atraso, r.Atraso); Assert.Equal(atrasado, r.Atrasado);
    }

    [Fact]
    public void Dia20_SinContactos_InformaSolo20()
    {
        var r = SeguimientoRules.Evaluar(F, [], D(25));
        Assert.Equal(MotivoRecontacto.VeinteDias, r.Motivo); Assert.Equal(D(20), r.Vencimiento); Assert.Equal(5, r.Atraso); Assert.True(r.Atrasado);
    }

    [Fact]
    public void ContactadoDespuesDel7_AntesDel20_NoPendiente_YAl20VuelvePendiente()
    {
        Assert.False(SeguimientoRules.Evaluar(F, [C(8)], D(15)).Pendiente);
        var r = SeguimientoRules.Evaluar(F, [C(8)], D(20));
        Assert.True(r.Pendiente); Assert.Equal(MotivoRecontacto.VeinteDias, r.Motivo);
    }

    [Fact]
    public void ContactoAntesDel7_NoCubreElHito7()
    {
        var r = SeguimientoRules.Evaluar(F, [C(3)], D(8));
        Assert.True(r.Pendiente); Assert.Equal(MotivoRecontacto.SieteDias, r.Motivo);
    }

    [Fact]
    public void ContactoElMismoDiaDelHito_LoCubre() =>
        Assert.False(SeguimientoRules.Evaluar(F, [C(7)], D(9)).Pendiente);

    [Fact]
    public void ContactoDespuesDel20_NoPendiente() =>
        Assert.False(SeguimientoRules.Evaluar(F, [C(21)], D(40)).Pendiente);

    [Theory]
    [InlineData(TipoEstadoSeguimiento.Ganado)]
    [InlineData(TipoEstadoSeguimiento.Perdido)]
    public void UltimoContactoCerrado_NoPendienteYCerrado(TipoEstadoSeguimiento tipo)
    {
        var r = SeguimientoRules.Evaluar(F, [C(2, tipo)], D(30));
        Assert.False(r.Pendiente); Assert.True(r.Cerrado);
    }

    [Fact]
    public void ReabiertoConContactoAbiertoPosterior_VuelveALaRegla()
    {
        var r = SeguimientoRules.Evaluar(F, [C(2, TipoEstadoSeguimiento.Perdido), C(3)], D(8));
        Assert.True(r.Pendiente); Assert.False(r.Cerrado); Assert.Equal(MotivoRecontacto.SieteDias, r.Motivo);
    }

    [Fact]
    public void ProximoContactoFuturo_NoPendienteAunqueHayaHitoVencido() =>
        Assert.False(SeguimientoRules.Evaluar(F, [C(1, proximo: 30)], D(25)).Pendiente);

    [Theory]
    [InlineData(30, 0, false)]
    [InlineData(34, 4, true)]
    public void ProximoContactoVencido_PendienteReprogramado(int hoy, int atraso, bool atrasado)
    {
        var r = SeguimientoRules.Evaluar(F, [C(1, proximo: 30)], D(hoy));
        Assert.True(r.Pendiente); Assert.Equal(MotivoRecontacto.Reprogramado, r.Motivo); Assert.Equal(D(30), r.Vencimiento);
        Assert.Equal(atraso, r.Atraso); Assert.Equal(atrasado, r.Atrasado);
    }

    [Fact]
    public void SoloCuentaElProximoContactoDelUltimoContacto() =>
        // El primer contacto reprogramó, pero el último (día 8) no: rige la regla de hitos (20 todavía no venció).
        Assert.False(SeguimientoRules.Evaluar(F, [C(1, proximo: 9), C(8)], D(12)).Pendiente);

    [Fact]
    public void Seguible_SoloDesdeLaFechaDeInicio()
    {
        Assert.False(SeguimientoRules.EsSeguible(F, null));
        Assert.True(SeguimientoRules.EsSeguible(F, F));
        Assert.False(SeguimientoRules.EsSeguible(F, F.AddDays(1)));
    }

    [Fact]
    public void Textos()
    {
        Assert.Equal("Venta del 05/03/2026", SeguimientoRules.NotaVenta(new DateOnly(2026, 3, 5)));
        Assert.Equal("7 días", SeguimientoRules.MotivoTexto(MotivoRecontacto.SieteDias));
        Assert.Equal("reprogramado", SeguimientoRules.MotivoClave(MotivoRecontacto.Reprogramado));
        Assert.Equal(3, SeguimientoRules.DiasParaAtrasado);
    }
}
