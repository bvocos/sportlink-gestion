using Api.Features.Contabilidad;
using Api.Features.Contabilidad.Importador;
using Api.Shared.Common;
using Api.Shared.Database;

namespace Api.Tests;

/// <summary>Fase 3b, reglas puras: registros fuera de Caja, "Registrar en Caja", migración de gastos y catálogo.</summary>
public sealed class ContabilidadFase3bRulesTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 15);

    // ── Registro fuera de Caja (F-19) ─────────────────────────────────────────

    [Fact]
    public void RegistroFueraDeCaja_NoEsPrevistoNiVencido()
    {
        var mov = Guid.NewGuid();
        // Sin la marca, todo sigue como antes.
        Assert.True(PartidaRules.CuentaComoPrevista(EstadoPartida.Pendiente, null));
        Assert.True(PartidaRules.CuentaComoPrevista(EstadoPartida.Realizada, null));
        Assert.False(PartidaRules.CuentaComoPrevista(EstadoPartida.Realizada, mov));
        Assert.True(PartidaRules.EstaVencida(EstadoPartida.Realizada, null, Hoy.AddDays(-1), Hoy));
        // Con la marca: una Realizada sin movimiento es un hecho que no está en Caja, ni prevista ni vencida.
        Assert.False(PartidaRules.CuentaComoPrevista(EstadoPartida.Realizada, null, fueraDeCaja: true));
        Assert.False(PartidaRules.EstaVencida(EstadoPartida.Realizada, null, Hoy.AddDays(-30), Hoy, fueraDeCaja: true));
        Assert.True(PartidaRules.EsRegistroFueraDeCaja(EstadoPartida.Realizada, null, true));
        // La marca no vale en una pendiente (sigue prevista) ni en una conciliada o anulada.
        Assert.True(PartidaRules.CuentaComoPrevista(EstadoPartida.Pendiente, null, fueraDeCaja: true));
        Assert.False(PartidaRules.EsRegistroFueraDeCaja(EstadoPartida.Pendiente, null, true));
        Assert.False(PartidaRules.EsRegistroFueraDeCaja(EstadoPartida.Realizada, mov, true));
        Assert.False(PartidaRules.EsRegistroFueraDeCaja(EstadoPartida.Anulada, null, true));
        Assert.False(PartidaRules.EsRegistroFueraDeCaja(EstadoPartida.Realizada, null, false));
    }

    [Fact]
    public void Catalogo_F19EsElRegistroFueraDeCaja_SinEquivalenteEnLaPlanilla_YConSuIndicador()
    {
        var f19 = FormulasContables.Todas.Single(f => f.Id == "F-19");
        Assert.Equal("Registro fuera de Caja", f19.Nombre);
        Assert.Equal(FormulasContables.SinEquivalente, f19.EquivalentePlanilla);
        Assert.Contains("saldo", f19.DiferenciaConPlanilla);
        Assert.Contains(FormulasContables.Indicadores, i => i.Clave == "registrosFueraDeCaja" && i.FormulaId == "F-19");
        Assert.DoesNotContain(FormulasContables.Todas, f => f.Nombre.Contains("Gastos registrados"));
    }

    // ── Registrar en Caja ─────────────────────────────────────────────────────

    [Fact]
    public void RegistrarEnCaja_SoloPendientesYRegistros_NuncaCambiosAnuladasNiConciliadas()
    {
        Partida P(EstadoPartida estado, RubroPartida rubro = RubroPartida.GastoOperativo, Guid? mov = null, bool fuera = false) =>
            new() { Estado = estado, Rubro = rubro, MovimientoCajaId = mov, FueraDeCaja = fuera, Concepto = "Alquiler" };
        Assert.Null(RegistrarEnCaja.MotivoNoAplica(P(EstadoPartida.Pendiente)));
        Assert.Null(RegistrarEnCaja.MotivoNoAplica(P(EstadoPartida.Realizada, fuera: true)));
        Assert.Equal(RegistrarEnCaja.NoAplicaCambio, RegistrarEnCaja.MotivoNoAplica(P(EstadoPartida.Pendiente, RubroPartida.CambioMoneda)));
        Assert.Equal(RegistrarEnCaja.NoAplicaAnulada, RegistrarEnCaja.MotivoNoAplica(P(EstadoPartida.Anulada)));
        Assert.Equal(RegistrarEnCaja.NoAplicaConciliada, RegistrarEnCaja.MotivoNoAplica(P(EstadoPartida.Realizada, mov: Guid.NewGuid())));
        Assert.Equal(RegistrarEnCaja.NoAplicaRealizada, RegistrarEnCaja.MotivoNoAplica(P(EstadoPartida.Realizada)));
    }

    [Fact]
    public void RegistrarEnCaja_ElConceptoIdentificaQueVieneDeContabilidad()
    {
        var p = new Partida { Rubro = RubroPartida.GastoOperativo, Concepto = "Alquiler" };
        Assert.Equal($"Contabilidad · {PartidaRules.Etiqueta(RubroPartida.GastoOperativo)}: Alquiler", RegistrarEnCaja.Concepto(p));
        var largo = RegistrarEnCaja.Concepto(new Partida { Rubro = RubroPartida.GastoOperativo, Concepto = new string('x', 600) });
        Assert.Equal(500, largo.Length);
        Assert.StartsWith(RegistrarEnCaja.PrefijoConcepto, largo);
    }

    // ── Migración de gastos ───────────────────────────────────────────────────

    [Fact]
    public void MigracionGastos_PartidaDelGasto_GastoOperativoUsdRealizadaFueraDeCaja()
    {
        var g = new Gasto
        {
            SucursalId = SeedData.SanFranciscoSucursalId, Fecha = Hoy.AddDays(-5), Categoria = " Combustible ", Descripcion = "Nafta camioneta",
            Importe = 120.456m, Observaciones = "Ticket 44"
        };
        var p = MigracionGastos.Partida(g);
        Assert.Equal((RubroPartida.GastoOperativo, TipoPartida.Egreso, MonedaCaja.USD, EstadoPartida.Realizada, true),
            (p.Rubro, p.Tipo, p.Moneda, p.Estado, p.FueraDeCaja));
        Assert.Equal((g.SucursalId, g.Fecha, "Combustible", "Nafta camioneta", "Ticket 44"), (p.SucursalId, p.Fecha, p.Concepto, p.Detalle, p.Nota));
        Assert.Equal((120.46m, 120.46m), (p.Importe, p.ImporteUsd));
        Assert.Equal($"gasto:{g.Id}", p.ExternalKey);
        Assert.Null(p.MovimientoCajaId);
        Assert.True(PartidaRules.EsRegistroFueraDeCaja(p.Estado, p.MovimientoCajaId, p.FueraDeCaja));
        // Sin categoría ni descripción.
        var vacio = MigracionGastos.Partida(new Gasto { Fecha = Hoy, Categoria = "  ", Descripcion = "", Importe = 1 });
        Assert.Equal(("Gasto", null, null), (vacio.Concepto, vacio.Detalle, vacio.Nota));
    }

    [Fact]
    public void MigracionGastos_Raros_NoSeMigran()
    {
        Gasto G(decimal importe, DateOnly fecha) => new() { Importe = importe, Fecha = fecha, Categoria = "X" };
        Assert.Null(MigracionGastos.MotivoRaro(G(10, Hoy), Hoy));
        Assert.Null(MigracionGastos.MotivoRaro(G(0.01m, new DateOnly(2001, 1, 1)), Hoy));
        Assert.NotNull(MigracionGastos.MotivoRaro(G(0, Hoy), Hoy));
        Assert.NotNull(MigracionGastos.MotivoRaro(G(-5, Hoy), Hoy));
        Assert.NotNull(MigracionGastos.MotivoRaro(G(10, new DateOnly(1900, 1, 1)), Hoy));
        Assert.NotNull(MigracionGastos.MotivoRaro(G(10, new DateOnly(2999, 1, 1)), Hoy));
        Assert.NotNull(MigracionGastos.MotivoRaro(G(10, Hoy.AddDays(1)), Hoy));
    }

    // ── Importador: huella ────────────────────────────────────────────────────

    [Fact]
    public void Huella_SinLaMarcaEsLaDeSiempre_ConLaMarcaCambia()
    {
        var p = new Partida
        {
            Rubro = RubroPartida.GastoOperativo, Fecha = Hoy, Concepto = "A", Moneda = MonedaCaja.USD, Importe = 100, Estado = EstadoPartida.Realizada
        };
        var sinMarca = ImportadorPlanillaService.Huella(p);
        p.FueraDeCaja = false;
        Assert.Equal(sinMarca, ImportadorPlanillaService.Huella(p));
        p.FueraDeCaja = true;
        Assert.NotEqual(sinMarca, ImportadorPlanillaService.Huella(p));
    }
}
