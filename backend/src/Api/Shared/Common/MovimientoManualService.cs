using System.Data;
using System.Security.Claims;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Shared.Common;

/// <summary>Qué salió mal al registrar un movimiento manual (cada caso tiene su respuesta HTTP).</summary>
public enum FallaMovimiento
{
    /// <summary>400 con el campo: caja inexistente, inactiva o de otra moneda; cotización faltante.</summary>
    Validacion,
    /// <summary>403: caja de banco sin el permiso caja.moverBanco.</summary>
    Prohibido,
    /// <summary>409: el retiro supera el saldo de la caja.</summary>
    Conflicto
}

/// <param name="Monto">Importe en la moneda de la caja (o en <paramref name="Moneda"/> si no se elige caja).</param>
/// <param name="Fecha">Fecha del movimiento; null = ahora (lo que hace Caja).</param>
public sealed record PedidoMovimientoManual(TipoMovimiento Tipo, decimal Monto, string Concepto, Guid? CuentaCajaId,
    MonedaCaja? Moneda, decimal? Cotizacion, DateTimeOffset? Fecha = null);

public sealed record ResultadoMovimientoManual(MovimientoCaja? Movimiento, string CuentaNombre, FallaMovimiento? Falla, string? Campo, string? Mensaje)
{
    public static ResultadoMovimientoManual Fallo(FallaMovimiento falla, string mensaje, string? campo = null) => new(null, "", falla, campo, mensaje);
}

/// <summary>
/// Ingresar o retirar dinero de una caja, tal como lo hace "Registrar movimiento" en Caja: resolver la caja, controlar el
/// permiso de banco, la cotización de las cajas en pesos (equivalente USD a esa cotización; el saldo en USD de la caja en
/// pesos se valúa después a costo promedio) y, en un retiro, que alcance el saldo; todo con la sucursal bloqueada.
/// Lo usan Caja (POST /api/caja/movimientos) y Contabilidad ("Registrar en Caja", que concilia la partida en la
/// misma transacción con <c>antesDeGuardar</c>; si devuelve un motivo, se deshace todo y responde 409).
/// </summary>
public static class MovimientoManualService
{
    public static async Task<ResultadoMovimientoManual> Registrar(AppDbContext db, ClaimsPrincipal user, Guid sucursalId,
        PedidoMovimientoManual pedido, Func<MovimientoCaja, Task<string?>>? antesDeGuardar, CancellationToken ct)
    {
        var resuelta = await CuentasCajaService.ResolverCaja(db, sucursalId, pedido.CuentaCajaId, pedido.Moneda, ct);
        if (resuelta.Error is not null) return ResultadoMovimientoManual.Fallo(FallaMovimiento.Validacion, resuelta.Error, "cuentaCajaId");
        var cuenta = resuelta.Cuenta!;
        if (CuentasCajaService.MotivoBloqueoManual(user, cuenta, pedido.Tipo) is { } bloqueo)
            return ResultadoMovimientoManual.Fallo(FallaMovimiento.Prohibido, bloqueo);
        var moneda = cuenta.Moneda;
        if (MonedaCajaService.Validate(moneda, pedido.Cotizacion) is { } errorCotizacion)
            return ResultadoMovimientoManual.Fallo(FallaMovimiento.Validacion, errorCotizacion, "cotizacion");
        var cotizacion = moneda == MonedaCaja.ARS ? pedido.Cotizacion : null;
        var montoUsd = MonedaCajaService.MontoUsd(pedido.Monto, moneda, cotizacion);
        if (db.Entry(cuenta).State == EntityState.Added) await db.SaveChangesAsync(ct);
        var cuentaId = cuenta.Id; var cuentaNombre = cuenta.Nombre;
        var usaCuentas = await CuentasCajaService.UsaCuentasCaja(db, sucursalId, ct);

        var executionStrategy = db.Database.CreateExecutionStrategy();
        var attempt = 0;
        return await executionStrategy.ExecuteAsync(async () =>
        {
            if (attempt++ > 0) db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            // Serializa movimientos de una misma sucursal para que retiros concurrentes no consuman el mismo saldo.
            await BloquearSucursal(db, sucursalId, ct);
            if (pedido.Tipo == TipoMovimiento.Retiro)
            {
                var saldo = await CuentasCajaService.Saldo(db, cuentaId, ct);
                if (pedido.Monto > saldo)
                    // Sin varias cajas el mensaje sigue siendo el de siempre (dólares / pesos en caja).
                    return ResultadoMovimientoManual.Fallo(FallaMovimiento.Conflicto,
                        usaCuentas ? RetiroSuperaSaldo(cuentaNombre, saldo) : ValidarRetiro(pedido.Tipo, pedido.Monto, saldo, moneda)!);
            }

            var movimiento = new MovimientoCaja
            {
                Tipo = pedido.Tipo, Monto = montoUsd, Concepto = pedido.Concepto,
                MonedaCobro = moneda, ImporteMonedaCobro = CuentasCajaService.Redondear(pedido.Monto),
                CotizacionAplicada = cotizacion, CuentaCajaId = cuentaId,
                Usuario = NombreUsuario(user), Fecha = pedido.Fecha ?? DateTimeOffset.UtcNow, SucursalId = sucursalId
            };
            db.MovimientosCaja.Add(movimiento);
            // Lo que el llamador agrega en la misma transacción (todo o nada). Si devuelve un motivo, no se guarda nada.
            if (antesDeGuardar is not null && await antesDeGuardar(movimiento) is { } motivo)
            {
                db.ChangeTracker.Clear();
                return ResultadoMovimientoManual.Fallo(FallaMovimiento.Conflicto, motivo);
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new ResultadoMovimientoManual(movimiento, cuentaNombre, null, null, null);
        });
    }

    public static string? ValidarRetiro(TipoMovimiento tipo, decimal monto, decimal saldo, MonedaCaja moneda = MonedaCaja.USD) =>
        tipo == TipoMovimiento.Retiro && monto > saldo
            ? moneda == MonedaCaja.ARS
                ? FormatoArgentina.Texto($"El retiro supera los pesos disponibles en caja ({saldo:N2}).")
                : FormatoArgentina.Texto($"El retiro supera los dólares disponibles en caja ({saldo:N2}).")
            : null;

    public static string RetiroSuperaSaldo(string caja, decimal saldo) =>
        FormatoArgentina.Texto($"El retiro supera el saldo disponible en {caja} ({saldo:N2}).");

    public static Task BloquearSucursal(AppDbContext db, Guid sucursalId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"Sucursales\" WHERE \"Id\" = {sucursalId} FOR UPDATE", ct);

    public static string NombreUsuario(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue("usuario") ?? "sistema";
}
