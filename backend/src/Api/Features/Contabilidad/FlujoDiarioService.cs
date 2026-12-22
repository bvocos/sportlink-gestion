using System.Security.Claims;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Contabilidad;

/// <summary>Componente de una celda del flujo: el "SUMAR.SI.CONJUNTO inspeccionable".</summary>
public sealed record ComponenteFlujo(
    string Origen, Guid Id, DateOnly Fecha, string Concepto, decimal Importe, bool EsReal, bool Vencido,
    Guid? VentaId, Guid? CuotaId, Guid? MovimientoCajaId, Guid? PartidaId, string? Caja, string? TipoMovimiento,
    string? Observacion = null, Guid? GrupoCambioId = null);

/// <summary>Registros fuera de Caja con fecha en el rango (F-19): informativos, nunca suman a un saldo.</summary>
public sealed record RegistrosFueraDeCaja(int Cantidad, decimal Ars, decimal Usd);

/// <summary>
/// Flujo diario de fondos de la sucursal activa (F-05 a F-20). Lo real sale de MovimientoCaja; lo previsto, de
/// partidas pendientes y cuotas con saldo. Las dos monedas corren en paralelo y nunca se convierten.
/// Todas las sumas se agrupan en la base (por día, moneda y columna); el armado de filas es <see cref="FlujoDiarioCalculo"/>.
/// <para>
/// Registros fuera de Caja (F-19, Fase 3b): hechos que ocurrieron y nunca pasaron por Caja (gastos migrados, filas
/// de la planilla sin movimiento). No son ni reales ni previstos: se cuentan aparte en <see cref="RegistrosFueraDeCaja"/>.
/// </para>
/// </summary>
public static class FlujoDiarioService
{
    public const string ZonaArgentina = "America/Argentina/Buenos_Aires";
    private static readonly TimeSpan OffsetArgentina = TimeSpan.FromHours(-3);

    /// <summary>Instante (UTC) en que empieza el día argentino.</summary>
    public static DateTimeOffset InicioDia(DateOnly dia) =>
        new DateTimeOffset(dia.ToDateTime(TimeOnly.MinValue), OffsetArgentina).ToUniversalTime();

    public static DateOnly DiaArgentino(DateTimeOffset instante) => FechaArgentina.Hoy(instante);

    private sealed record MovimientoClasificable(DateOnly Dia, MonedaCaja Moneda, RubroPartida? Rubro, bool EsVenta, bool EsTransferencia,
        TipoMovimiento Tipo, decimal Importe, Guid[] Ids);

    /// <summary>Movimientos de Caja visibles, con la moneda de su caja y el rubro de la partida que los concilia (si hay).</summary>
    private static IQueryable<MovimientoConRubro> Movimientos(AppDbContext db, ClaimsPrincipal user) =>
        from m in db.MovimientosCaja.AsNoTracking().WhereVisibleParaUsuario(user)
        join p in db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user) on (Guid?)m.Id equals p.MovimientoCajaId into pj
        from p in pj.DefaultIfEmpty()
        select new MovimientoConRubro
        {
            Id = m.Id, Fecha = m.Fecha, Moneda = m.CuentaCaja!.Moneda, CajaNombre = m.CuentaCaja!.Nombre, Tipo = m.Tipo,
            Importe = m.ImporteMonedaCobro, Concepto = m.Concepto,
            VentaId = m.VentaId, CuotaId = m.CuotaId, CobroVentaId = m.CobroVentaId, TransferenciaCajaId = m.TransferenciaCajaId,
            PartidaId = p == null ? (Guid?)null : p.Id, Rubro = p == null ? (RubroPartida?)null : p.Rubro,
            ImporteVenta = p == null ? null : p.ImporteVenta, Comision = p == null ? null : p.Comision
        };

    private sealed class MovimientoConRubro
    {
        public Guid Id { get; init; }
        public DateTimeOffset Fecha { get; init; }
        public MonedaCaja Moneda { get; init; }
        public string CajaNombre { get; init; } = "";
        public TipoMovimiento Tipo { get; init; }
        public decimal Importe { get; init; }
        public string Concepto { get; init; } = "";
        public Guid? VentaId { get; init; }
        public Guid? CuotaId { get; init; }
        public Guid? CobroVentaId { get; init; }
        public Guid? TransferenciaCajaId { get; init; }
        public Guid? PartidaId { get; init; }
        public RubroPartida? Rubro { get; init; }
        public decimal? ImporteVenta { get; init; }
        public decimal? Comision { get; init; }
    }

    private static IQueryable<Partida> PartidasPrevistas(AppDbContext db, ClaimsPrincipal user) =>
        db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user)
            .Where(p => p.Estado == EstadoPartida.Pendiente || p.Estado == EstadoPartida.Realizada && p.MovimientoCajaId == null && !p.FueraDeCaja);

    /// <summary>Cuotas con saldo pendiente de ventas no canceladas, sin una partida de cobro que las reemplace (F-18).</summary>
    private static IQueryable<Cuota> CuotasPrevistas(AppDbContext db, ClaimsPrincipal user) =>
        db.Cuotas.AsNoTracking().WhereVisibleParaUsuario(user)
            .Where(c => c.ImportePactado - c.ImportePagado > 0
                && (c.Estado == EstadoCuota.Pendiente || c.Estado == EstadoCuota.PagadaParcial || c.Estado == EstadoCuota.Vencida)
                && c.Venta.Estado != EstadoVenta.Cancelada
                && !db.Partidas.Any(p => p.CuotaId == c.Id && p.Rubro == RubroPartida.CobroVenta && p.Estado != EstadoPartida.Anulada));

    public static async Task<(ResultadoFlujo Resultado, RegistrosFueraDeCaja FueraDeCaja)> Calcular(AppDbContext db, ClaimsPrincipal user,
        Guid sucursalId, DateOnly desde, DateOnly hasta, bool incluirVencidosEnHoy, DateOnly hoy, CancellationToken ct)
    {
        // F-13: un rango que empieza en el futuro se calcula desde hoy (saldo de Caja + lo real de hoy + lo previsto
        // hasta la víspera de "desde") y se muestra desde "desde".
        var desdeCalculo = desde > hoy ? hoy : desde;
        var inicio = InicioDia(desdeCalculo);
        // Lo real llega hasta el final de hoy (o del rango, si termina antes).
        var finReal = InicioDia((hasta < hoy ? hasta : hoy).AddDays(1));
        var movimientos = Movimientos(db, user);

        // F-13: saldo inicial por moneda de la caja.
        var saldosIniciales = await movimientos.Where(m => m.Fecha < inicio)
            .GroupBy(m => m.Moneda)
            .Select(g => new { Moneda = g.Key, Saldo = g.Sum(m => m.Tipo == TipoMovimiento.Ingreso ? m.Importe : -m.Importe) })
            .ToListAsync(ct);

        // Real: agrupado por día argentino, moneda y lo que decide la columna (F-05, F-16, F-17, F-18).
        var reales = await movimientos.Where(m => m.Fecha >= inicio && m.Fecha < finReal)
            .GroupBy(m => new
            {
                Dia = DateOnly.FromDateTime(m.Fecha.UtcDateTime.AddHours(-3)), m.Moneda, m.Rubro,
                EsVenta = m.VentaId != null || m.CuotaId != null || m.CobroVentaId != null,
                EsTransferencia = m.TransferenciaCajaId != null, m.Tipo
            })
            .Select(g => new MovimientoClasificable(g.Key.Dia, g.Key.Moneda, g.Key.Rubro, g.Key.EsVenta, g.Key.EsTransferencia, g.Key.Tipo,
                g.Sum(m => m.Importe), EF.Functions.ArrayAgg(g.Select(m => m.Id))))
            .ToListAsync(ct);
        var aportesReales = reales.Select(r =>
        {
            var columna = PartidaRules.ClasificarMovimiento(r.Rubro, r.EsVenta, r.EsTransferencia);
            return new AporteFlujo(r.Dia, r.Moneda, columna, PartidaRules.ImporteEnColumna(columna, r.Tipo, r.Importe), r.Ids);
        }).ToList();

        // Previsto (incluye vencidos: fecha < hoy). Hasta el final del rango o hoy + 6 (indicador de próximos 7 días).
        var limite = hasta > hoy.AddDays(6) ? hasta : hoy.AddDays(6);
        var partidas = await PartidasPrevistas(db, user).Where(p => p.Fecha <= limite)
            .GroupBy(p => new { p.Fecha, p.Moneda, p.Rubro, p.Tipo })
            .Select(g => new { g.Key.Fecha, g.Key.Moneda, g.Key.Rubro, g.Key.Tipo, Importe = g.Sum(p => p.Importe), Ids = EF.Functions.ArrayAgg(g.Select(p => p.Id)) })
            .ToListAsync(ct);
        var cuotas = await CuotasPrevistas(db, user).Where(c => c.FechaVencimiento <= limite)
            .GroupBy(c => c.FechaVencimiento)
            .Select(g => new { Fecha = g.Key, Importe = g.Sum(c => c.ImportePactado - c.ImportePagado), Ids = EF.Functions.ArrayAgg(g.Select(c => c.Id)) })
            .ToListAsync(ct);
        // Las patas de un cambio de moneda van firmadas por su tipo (F-22); el resto, en positivo en su columna.
        var previsto = partidas.Select(p => new AporteFlujo(p.Fecha, p.Moneda, PartidaRules.ColumnaPrevista(p.Rubro), PartidaRules.ImportePrevisto(p.Rubro, p.Tipo, p.Importe), p.Ids))
            .Concat(cuotas.Select(c => new AporteFlujo(c.Fecha, MonedaCaja.USD, ColumnaFlujo.CobroVenta, c.Importe, c.Ids)))
            .ToList();

        var config = await db.SucursalesContabilidadConfig.AsNoTracking().WhereVisibleParaUsuario(user).SingleOrDefaultAsync(ct);
        var resultado = FlujoDiarioCalculo.Calcular(new EntradaFlujo(desdeCalculo, hasta, hoy,
            saldosIniciales.Where(x => x.Moneda == MonedaCaja.ARS).Sum(x => x.Saldo),
            saldosIniciales.Where(x => x.Moneda == MonedaCaja.USD).Sum(x => x.Saldo),
            aportesReales, previsto, incluirVencidosEnHoy, config?.MinimoCajaArs, config?.MinimoCajaUsd, desde > hoy ? desde : null));

        // F-19: informativo, no suma a ningún saldo.
        var fuera = await db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user)
            .Where(p => p.FueraDeCaja && p.Estado == EstadoPartida.Realizada && p.MovimientoCajaId == null && p.Fecha >= desde && p.Fecha <= hasta)
            .GroupBy(p => p.Moneda).Select(g => new { Moneda = g.Key, Importe = g.Sum(p => p.Importe), Cantidad = g.Count() }).ToListAsync(ct);
        return (resultado, new RegistrosFueraDeCaja(fuera.Sum(x => x.Cantidad),
            fuera.Where(x => x.Moneda == MonedaCaja.ARS).Sum(x => x.Importe), fuera.Where(x => x.Moneda == MonedaCaja.USD).Sum(x => x.Importe)));
    }

    /// <summary>
    /// Componentes exactos de una celda (fecha, columna, moneda), con la misma regla que el flujo (F-12).
    /// Importe en el sentido de la columna: la suma de los componentes es el valor de la celda.
    /// </summary>
    public static async Task<List<ComponenteFlujo>> Detalle(AppDbContext db, ClaimsPrincipal user, DateOnly fecha, ColumnaFlujo columna,
        MonedaCaja moneda, bool incluirVencidosEnHoy, DateOnly hoy, CancellationToken ct)
    {
        var resultado = new List<ComponenteFlujo>();
        if (fecha <= hoy)
        {
            var inicio = InicioDia(fecha); var fin = InicioDia(fecha.AddDays(1));
            var delDia = await Movimientos(db, user).Where(m => m.Fecha >= inicio && m.Fecha < fin && m.Moneda == moneda)
                .OrderBy(m => m.Fecha).ToListAsync(ct);
            foreach (var m in delDia)
            {
                var col = PartidaRules.ClasificarMovimiento(m.Rubro, m.VentaId != null || m.CuotaId != null || m.CobroVentaId != null, m.TransferenciaCajaId != null);
                if (col != columna) continue;
                resultado.Add(new ComponenteFlujo("MovimientoCaja", m.Id, fecha, m.Concepto, PartidaRules.ImporteEnColumna(col, m.Tipo, m.Importe),
                    true, false, m.VentaId, m.CuotaId, m.Id, m.PartidaId, m.CajaNombre, m.Tipo.ToString(),
                    PartidaRules.TextoComision(m.ImporteVenta, m.Comision, m.Importe, m.Moneda)));
            }
        }
        if (fecha >= hoy)
        {
            var incluirVencidos = fecha == hoy && incluirVencidosEnHoy;
            var partidas = await PartidasPrevistas(db, user)
                .Where(p => p.Moneda == moneda && (p.Fecha == fecha || incluirVencidos && p.Fecha < hoy))
                .OrderBy(p => p.Fecha).ThenBy(p => p.Concepto).ToListAsync(ct);
            resultado.AddRange(partidas.Where(p => PartidaRules.ColumnaPrevista(p.Rubro) == columna).Select(p =>
                new ComponenteFlujo("Partida", p.Id, p.Fecha, p.Concepto, PartidaRules.ImportePrevisto(p.Rubro, p.Tipo, p.Importe), false, p.Fecha < hoy,
                    p.VentaId, p.CuotaId, p.MovimientoCajaId, p.Id, null, null,
                    PartidaRules.TextoComision(p.ImporteVenta, p.Comision, p.Importe, p.Moneda, realizado: false), p.GrupoCambioId)));
            if (columna == ColumnaFlujo.CobroVenta && moneda == MonedaCaja.USD)
            {
                var cuotas = await CuotasPrevistas(db, user)
                    .Where(c => c.FechaVencimiento == fecha || incluirVencidos && c.FechaVencimiento < hoy)
                    .OrderBy(c => c.FechaVencimiento).ThenBy(c => c.Numero)
                    .Select(c => new { c.Id, c.VentaId, c.Numero, c.FechaVencimiento, Saldo = c.ImportePactado - c.ImportePagado,
                        Cliente = c.Venta.Cliente.Apellido + ", " + c.Venta.Cliente.Nombre })
                    .ToListAsync(ct);
                resultado.AddRange(cuotas.Select(c => new ComponenteFlujo("Cuota", c.Id, c.FechaVencimiento,
                    $"Cuota {c.Numero} · {c.Cliente}", c.Saldo, false, c.FechaVencimiento < hoy, c.VentaId, c.Id, null, null, null, null)));
            }
        }
        return resultado;
    }
}
