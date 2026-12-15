using System.Security.Claims;
using Api.Features.Auth;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Shared.Common;

/// <summary>Resultado de elegir una caja: la caja o el mensaje de error (400).</summary>
public sealed record CajaResuelta(CuentaCaja? Cuenta, string? Error)
{
    public static CajaResuelta Ok(CuentaCaja cuenta) => new(cuenta, null);
    public static CajaResuelta Falla(string error) => new(null, error);
}

/// <summary>Una parte de un cobro dividido: la caja y lo que entra en ella, en USD.</summary>
public sealed record PagoParteRequest(Guid CuentaCajaId, decimal ImporteUsd);

/// <summary>Parte ya validada: caja, USD, importe en la moneda de la caja y cotización (solo en pesos).</summary>
public sealed record ParteResuelta(CuentaCaja Cuenta, decimal ImporteUsd, decimal ImporteMoneda, decimal? Cotizacion);

/// <summary>Partes de un cobro o el error (400) con el campo al que corresponde.</summary>
public sealed record PartesResueltas(IReadOnlyList<ParteResuelta> Partes, decimal? Cotizacion, string? Error, string Campo = "pagos")
{
    public static PartesResueltas Falla(string error, string campo = "pagos") => new([], null, error, campo);
}

/// <summary>Importes de una transferencia entre cajas: lo que sale del origen, lo que entra al destino y el equivalente USD de ambas patas.</summary>
public sealed record ImportesTransferencia(decimal MontoUsd, decimal ImporteOrigen, decimal ImporteDestino);

/// <summary>Lo mínimo de un movimiento de una caja en pesos para calcular su equivalente USD a costo promedio.</summary>
public sealed record MovimientoCostoPromedio(Guid Id, TipoMovimiento Tipo, DateTimeOffset Fecha, DateTimeOffset CreatedAt,
    decimal ImportePesos, decimal MontoUsd);

/// <summary>
/// Cajas por sucursal. Todas las sucursales tienen dos cajas predeterminadas ("Efectivo dólares" / "Efectivo pesos");
/// las que tienen <see cref="Sucursal.UsaCuentasCaja"/> pueden sumar otras (bancos, otras cajas de efectivo).
/// Regla única de resolución para todos los flujos de dinero.
/// </summary>
public static class CuentasCajaService
{
    public const string NombreEfectivoUsd = "Efectivo dólares";
    public const string NombreEfectivoArs = "Efectivo pesos";
    public const string SinPermisoRetiroBanco = "No tenés permiso para retirar dinero de cajas de banco.";
    public const string SinPermisoIngresoBanco = "No tenés permiso para ingresar dinero en cajas de banco.";
    public const string CajaInexistente = "La caja elegida no existe en la sucursal activa.";
    public const string CajaInactiva = "La caja elegida está inactiva.";
    public const string SucursalSinCuentas = "Esta sucursal no trabaja con varias cajas.";

    public static string NombreMoneda(MonedaCaja moneda) => moneda == MonedaCaja.ARS ? "pesos" : "dólares";
    public static string MonedaContradice(MonedaCaja moneda) => $"La caja elegida es en {NombreMoneda(moneda)}.";
    public static string NombrePredeterminada(MonedaCaja moneda) => moneda == MonedaCaja.ARS ? NombreEfectivoArs : NombreEfectivoUsd;

    /// <summary>Crea las dos cajas predeterminadas de la sucursal si faltan (idempotente) y guarda.</summary>
    public static async Task EnsureDefaults(AppDbContext db, Guid sucursalId, CancellationToken ct = default)
    {
        var added = false;
        foreach (var moneda in new[] { MonedaCaja.USD, MonedaCaja.ARS })
        {
            if (await BuscarPredeterminada(db, sucursalId, moneda, ct) is not null) continue;
            db.CuentasCaja.Add(await NuevaPredeterminada(db, sucursalId, moneda, ct));
            added = true;
        }
        if (added) await db.SaveChangesAsync(ct);
    }

    /// <summary>Caja predeterminada de la moneda. Si falta, la agrega al contexto (se guarda con el próximo SaveChanges).</summary>
    public static async Task<CuentaCaja> Predeterminada(AppDbContext db, Guid sucursalId, MonedaCaja moneda, CancellationToken ct = default)
    {
        var cuenta = await BuscarPredeterminada(db, sucursalId, moneda, ct);
        if (cuenta is not null) return cuenta;
        cuenta = await NuevaPredeterminada(db, sucursalId, moneda, ct);
        db.CuentasCaja.Add(cuenta);
        return cuenta;
    }

    /// <summary>
    /// Con caja: debe ser de la sucursal y estar activa; su moneda manda (si además viene una moneda distinta, error).
    /// Sin caja: la predeterminada de la moneda pedida (USD por defecto). Sin varias cajas, solo se aceptan las predeterminadas.
    /// </summary>
    public static async Task<CajaResuelta> ResolverCaja(AppDbContext db, Guid sucursalId, Guid? cuentaCajaId,
        MonedaCaja? moneda, CancellationToken ct = default)
    {
        if (!cuentaCajaId.HasValue || cuentaCajaId == Guid.Empty)
            return CajaResuelta.Ok(await Predeterminada(db, sucursalId, moneda ?? MonedaCaja.USD, ct));
        var cuenta = await db.CuentasCaja.IgnoreQueryFilters()
            .SingleOrDefaultAsync(x => x.Id == cuentaCajaId.Value && x.SucursalId == sucursalId, ct);
        if (cuenta is null) return CajaResuelta.Falla(CajaInexistente);
        if (!cuenta.Activa) return CajaResuelta.Falla(CajaInactiva);
        if (moneda.HasValue && moneda.Value != cuenta.Moneda) return CajaResuelta.Falla(MonedaContradice(cuenta.Moneda));
        if (!cuenta.EsPredeterminada && !await UsaCuentasCaja(db, sucursalId, ct)) return CajaResuelta.Falla(SucursalSinCuentas);
        return CajaResuelta.Ok(cuenta);
    }

    public static async Task<bool> UsaCuentasCaja(AppDbContext db, Guid sucursalId, CancellationToken ct = default) =>
        await db.Sucursales.AsNoTracking().Where(x => x.Id == sucursalId).Select(x => x.UsaCuentasCaja).SingleOrDefaultAsync(ct);

    /// <summary>Saldo de la caja en su propia moneda.</summary>
    public static async Task<decimal> Saldo(AppDbContext db, Guid cuentaCajaId, CancellationToken ct = default) =>
        await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.CuentaCajaId == cuentaCajaId)
            .SumAsync(x => x.Tipo == TipoMovimiento.Ingreso ? x.ImporteMonedaCobro : -x.ImporteMonedaCobro, ct);

    /// <summary>
    /// Saldos por caja de la sucursal: en la moneda de la caja y en su equivalente USD.
    /// Cajas en dólares: el equivalente es la suma de Monto (USD). Cajas en pesos: costo promedio
    /// (<see cref="CostoPromedioUsd"/>), para que una caja en pesos en cero no arrastre diferencias de cotización.
    /// </summary>
    public static async Task<Dictionary<Guid, (decimal Saldo, decimal SaldoUsd)>> Saldos(AppDbContext db, Guid sucursalId, CancellationToken ct = default)
    {
        var saldos = (await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.SucursalId == sucursalId)
            .GroupBy(x => x.CuentaCajaId)
            .Select(g => new
            {
                g.Key,
                Saldo = g.Sum(x => x.Tipo == TipoMovimiento.Ingreso ? x.ImporteMonedaCobro : -x.ImporteMonedaCobro),
                SaldoUsd = g.Sum(x => x.Tipo == TipoMovimiento.Ingreso ? x.Monto : -x.Monto)
            }).ToListAsync(ct))
            .ToDictionary(x => x.Key, x => (x.Saldo, x.SaldoUsd));

        // Una sola consulta con las columnas justas de los movimientos de las cajas en pesos de la sucursal.
        var movimientosPesos = await db.MovimientosCaja.IgnoreQueryFilters()
            .Where(x => x.SucursalId == sucursalId && x.CuentaCaja!.Moneda == MonedaCaja.ARS)
            .Select(x => new { x.CuentaCajaId, Mov = new MovimientoCostoPromedio(x.Id, x.Tipo, x.Fecha, x.CreatedAt, x.ImporteMonedaCobro, x.Monto) })
            .ToListAsync(ct);
        foreach (var caja in movimientosPesos.GroupBy(x => x.CuentaCajaId))
        {
            var saldo = saldos.GetValueOrDefault(caja.Key).Saldo;
            saldos[caja.Key] = (saldo, CostoPromedioUsd(caja.Select(x => x.Mov)));
        }
        return saldos;
    }

    /// <summary>
    /// Equivalente USD de una caja en pesos a costo promedio. Recorre los movimientos en orden (Fecha, CreatedAt, Id):
    /// un ingreso suma pesos y USD; un retiro saca USD en la misma proporción que los pesos que salen.
    /// Si los pesos quedan en cero, el equivalente es exactamente cero (sin residuos de cotización).
    /// </summary>
    public static decimal CostoPromedioUsd(IEnumerable<MovimientoCostoPromedio> movimientos)
    {
        decimal pesos = 0m, usd = 0m;
        foreach (var m in movimientos.OrderBy(x => x.Fecha).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id))
        {
            if (m.Tipo == TipoMovimiento.Ingreso)
            {
                pesos += m.ImportePesos; usd += m.MontoUsd;
            }
            else
            {
                var usdQueSale = pesos > 0 ? usd * (m.ImportePesos / pesos) : m.MontoUsd;
                pesos -= m.ImportePesos; usd -= usdQueSale;
            }
            if (pesos < 0.005m) usd = 0m;
        }
        return Redondear(usd);
    }

    /// <summary>
    /// Movimiento manual (Ingresar / Retirar dinero). Efectivo: alcanza caja.crear (lo exige el endpoint).
    /// Banco: ingresar y retirar requieren ser administrador o tener caja.moverBanco.
    /// Devuelve el motivo del rechazo (403) o null si está permitido.
    /// No aplica a transferencias entre cajas ni a cobros de ventas y cuotas.
    /// </summary>
    public static string? MotivoBloqueoManual(ClaimsPrincipal user, CuentaCaja cuenta, TipoMovimiento tipo)
    {
        if (cuenta.Tipo != TipoCuentaCaja.Banco || user.IsInRole("Administrador")) return null;
        if (PermisosMatriz.DesdeClaims(user).Puede("caja", "moverBanco")) return null;
        return tipo == TipoMovimiento.Retiro ? SinPermisoRetiroBanco : SinPermisoIngresoBanco;
    }

    public static bool PuedeMoverManualmente(ClaimsPrincipal user, CuentaCaja cuenta, TipoMovimiento tipo) =>
        MotivoBloqueoManual(user, cuenta, tipo) is null;

    /// <summary>
    /// USD→USD: ambas patas el importe. USD→ARS: USD = importe, destino = importe × cotización.
    /// ARS→USD: USD = importe / cotización, destino = USD. ARS→ARS: USD = importe / cotización, destino = importe.
    /// </summary>
    public static ImportesTransferencia CalcularTransferencia(MonedaCaja origen, MonedaCaja destino, decimal importe, decimal? cotizacion)
    {
        var importeOrigen = Redondear(importe);
        if (origen == MonedaCaja.USD && destino == MonedaCaja.USD) return new(importeOrigen, importeOrigen, importeOrigen);
        if (cotizacion is not > 0) throw new ArgumentOutOfRangeException(nameof(cotizacion), MonedaCajaService.CotizacionRequerida);
        return (origen, destino) switch
        {
            (MonedaCaja.USD, MonedaCaja.ARS) => new(importeOrigen, importeOrigen, Redondear(importe * cotizacion.Value)),
            (MonedaCaja.ARS, MonedaCaja.USD) => new(Redondear(importe / cotizacion.Value), importeOrigen, Redondear(importe / cotizacion.Value)),
            _ => new(Redondear(importe / cotizacion.Value), importeOrigen, importeOrigen)
        };
    }

    public const string ImporteParteInvalido = "Cada caja debe tener un importe mayor que cero, con hasta 2 decimales.";
    public const string CajaRepetida = "No repitas la misma caja en un cobro.";
    public static string SumaNoCoincide(decimal suma, decimal total) =>
        $"La suma de las cajas (USD {suma.ToString("N2", EsAr)}) no coincide con el total (USD {total.ToString("N2", EsAr)}).";
    private static readonly System.Globalization.CultureInfo EsAr = System.Globalization.CultureInfo.GetCultureInfo("es-AR");

    /// <summary>
    /// Validador único de un cobro dividido en cajas (entrega inicial, cobro de saldo, pago de cuota).
    /// Cada parte va en USD; las partes en pesos usan la única cotización del cobro. La suma debe ser exactamente el total.
    /// Con dos o más partes la sucursal debe trabajar con varias cajas.
    /// </summary>
    public static async Task<PartesResueltas> ResolverPartes(AppDbContext db, Guid sucursalId, IReadOnlyList<PagoParteRequest> pagos,
        decimal totalUsd, decimal? cotizacion, CancellationToken ct = default)
    {
        if (pagos.Count == 0) return PartesResueltas.Falla("Indicá en qué cajas se cobra.");
        if (pagos.Count > 1 && !await UsaCuentasCaja(db, sucursalId, ct)) return PartesResueltas.Falla(SucursalSinCuentas);
        if (pagos.Any(x => x.ImporteUsd <= 0 || decimal.Round(x.ImporteUsd, 2) != x.ImporteUsd))
            return PartesResueltas.Falla(ImporteParteInvalido);
        if (pagos.Select(x => x.CuentaCajaId).Distinct().Count() != pagos.Count) return PartesResueltas.Falla(CajaRepetida);
        var cuentas = new List<CuentaCaja>();
        foreach (var pago in pagos)
        {
            var resuelta = await ResolverCaja(db, sucursalId, pago.CuentaCajaId, null, ct);
            if (resuelta.Error is not null) return PartesResueltas.Falla(resuelta.Error);
            cuentas.Add(resuelta.Cuenta!);
        }
        var suma = pagos.Sum(x => x.ImporteUsd);
        if (suma != totalUsd) return PartesResueltas.Falla(SumaNoCoincide(suma, totalUsd));
        var conPesos = cuentas.Any(x => x.Moneda == MonedaCaja.ARS);
        var error = conPesos ? MonedaCajaService.Validate(MonedaCaja.ARS, cotizacion) : null;
        if (error is not null) return PartesResueltas.Falla(error, "cotizacion");
        var cot = conPesos ? cotizacion : null;
        var partes = pagos.Select((x, i) => new ParteResuelta(cuentas[i], x.ImporteUsd,
            MonedaCajaService.ImporteCobrado(x.ImporteUsd, cuentas[i].Moneda, cot),
            cuentas[i].Moneda == MonedaCaja.ARS ? cot : null)).ToList();
        return new(partes, cot, null);
    }

    /// <summary>Un cobro de una sola caja (Fase 1) expresado como una parte.</summary>
    public static ParteResuelta UnaParte(CuentaCaja cuenta, decimal totalUsd, decimal? cotizacion) => new(cuenta, totalUsd,
        MonedaCajaService.ImporteCobrado(totalUsd, cuenta.Moneda, cotizacion), cuenta.Moneda == MonedaCaja.ARS ? cotizacion : null);

    /// <summary>
    /// Un ingreso de caja por parte, todos con el mismo GrupoPagoId. El número de recibo va solo en la primera parte
    /// (así el índice único de recibos por sucursal sigue valiendo).
    /// </summary>
    public static List<MovimientoCaja> Ingresos(IReadOnlyList<ParteResuelta> partes, Func<MovimientoCaja> plantilla, int? numeroRecibo = null)
    {
        var grupo = Guid.NewGuid();
        return partes.Select((p, i) =>
        {
            var m = plantilla();
            m.Tipo = TipoMovimiento.Ingreso; m.GrupoPagoId = grupo; m.CuentaCajaId = p.Cuenta.Id;
            m.Monto = p.ImporteUsd; m.MonedaCobro = p.Cuenta.Moneda; m.ImporteMonedaCobro = p.ImporteMoneda;
            m.CotizacionAplicada = p.Cotizacion; m.NumeroRecibo = i == 0 ? numeroRecibo : null;
            // Las partes se guardan juntas: 1 µs de diferencia en Fecha conserva el orden en que se cargaron.
            m.Fecha = m.Fecha.AddTicks(i * 10);
            if (partes.Count > 1) m.Concepto = $"{m.Concepto} (parte {i + 1} de {partes.Count})";
            return m;
        }).ToList();
    }

    /// <summary>Guarda antes las cajas predeterminadas recién creadas que use alguna parte.</summary>
    public static async Task GuardarCajasNuevas(AppDbContext db, IEnumerable<ParteResuelta> partes, CancellationToken ct)
    {
        if (partes.Any(p => db.Entry(p.Cuenta).State == Microsoft.EntityFrameworkCore.EntityState.Added)) await db.SaveChangesAsync(ct);
    }

    public static decimal Redondear(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static async Task<CuentaCaja?> BuscarPredeterminada(AppDbContext db, Guid sucursalId, MonedaCaja moneda, CancellationToken ct) =>
        db.CuentasCaja.Local.FirstOrDefault(x => x.SucursalId == sucursalId && x.Moneda == moneda && x.EsPredeterminada)
        ?? await db.CuentasCaja.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.SucursalId == sucursalId && x.Moneda == moneda && x.EsPredeterminada, ct);

    private static async Task<CuentaCaja> NuevaPredeterminada(AppDbContext db, Guid sucursalId, MonedaCaja moneda, CancellationToken ct)
    {
        var nombre = NombrePredeterminada(moneda);
        // Si ya hay una caja no predeterminada con ese nombre, se distingue la predeterminada.
        if (await db.CuentasCaja.IgnoreQueryFilters().AnyAsync(x => x.SucursalId == sucursalId && x.Nombre == nombre, ct))
            nombre = $"{nombre} (predeterminada)";
        return new CuentaCaja
        {
            SucursalId = sucursalId, Nombre = nombre, Moneda = moneda, Tipo = TipoCuentaCaja.Efectivo,
            Activa = true, EsPredeterminada = true, Orden = moneda == MonedaCaja.USD ? 0 : 1
        };
    }
}
