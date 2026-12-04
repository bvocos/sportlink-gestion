using System.Security.Claims;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Shared.Common;

/// <summary>Resultado de elegir una caja: la caja o el mensaje de error (400).</summary>
public sealed record CajaResuelta(CuentaCaja? Cuenta, string? Error)
{
    public static CajaResuelta Ok(CuentaCaja cuenta) => new(cuenta, null);
    public static CajaResuelta Falla(string error) => new(null, error);
}

/// <summary>Importes de una transferencia entre cajas: lo que sale del origen, lo que entra al destino y el equivalente USD de ambas patas.</summary>
public sealed record ImportesTransferencia(decimal MontoUsd, decimal ImporteOrigen, decimal ImporteDestino);

/// <summary>
/// Cajas por sucursal. Todas las sucursales tienen dos cajas predeterminadas ("Efectivo dólares" / "Efectivo pesos");
/// las que tienen <see cref="Sucursal.UsaCuentasCaja"/> pueden sumar otras (bancos, otras cajas de efectivo).
/// Regla única de resolución para todos los flujos de dinero.
/// </summary>
public static class CuentasCajaService
{
    public const string NombreEfectivoUsd = "Efectivo dólares";
    public const string NombreEfectivoArs = "Efectivo pesos";
    public const string SoloAdministradorBanco = "Solo un administrador puede mover cajas de banco.";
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

    /// <summary>Saldos por caja de la sucursal: en la moneda de la caja y en su equivalente USD.</summary>
    public static async Task<Dictionary<Guid, (decimal Saldo, decimal SaldoUsd)>> Saldos(AppDbContext db, Guid sucursalId, CancellationToken ct = default) =>
        (await db.MovimientosCaja.IgnoreQueryFilters().Where(x => x.SucursalId == sucursalId)
            .GroupBy(x => x.CuentaCajaId)
            .Select(g => new
            {
                g.Key,
                Saldo = g.Sum(x => x.Tipo == TipoMovimiento.Ingreso ? x.ImporteMonedaCobro : -x.ImporteMonedaCobro),
                SaldoUsd = g.Sum(x => x.Tipo == TipoMovimiento.Ingreso ? x.Monto : -x.Monto)
            }).ToListAsync(ct))
        .ToDictionary(x => x.Key, x => (x.Saldo, x.SaldoUsd));

    /// <summary>Mover a mano (ingreso, retiro, transferencia) una caja de banco es exclusivo del administrador.</summary>
    public static bool PuedeMoverManualmente(ClaimsPrincipal user, CuentaCaja cuenta) =>
        cuenta.Tipo != TipoCuentaCaja.Banco || user.IsInRole("Administrador");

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
