using System.Security.Claims;
using Api.Features.Auth;
using Api.Features.Caja;
using Api.Shared.Common;
using Api.Shared.Database;
using Microsoft.EntityFrameworkCore;

namespace Api.Features.Contabilidad;

/// <param name="CuentaCajaId">Caja de la misma moneda que la partida (null: la predeterminada de esa moneda).</param>
/// <param name="Fecha">Fecha real del pago o cobro: hoy por defecto, nunca futura.</param>
/// <param name="Cotizacion">Solo para cajas en pesos (equivalente USD del movimiento); si falta, la de la partida.</param>
public record RegistrarEnCajaRequest(Guid? CuentaCajaId, DateOnly? Fecha, decimal? Cotizacion, bool Confirmo);

/// <summary>
/// "Registrar en Caja" (Fase 3b): convierte una partida pendiente (o un registro fuera de Caja) en real. Crea el
/// movimiento de Caja con la misma lógica que el registro manual de Caja (<see cref="MovimientoManualService"/>) y
/// concilia la partida con él en la misma transacción: todo o nada. Es la única acción de Contabilidad que escribe en Caja.
/// </summary>
public static class RegistrarEnCaja
{
    public const string PrefijoConcepto = "Contabilidad · ";
    public const string SinPermisoCaja = "Para registrar en Caja hace falta además el permiso de Caja \"Crear\" (registrar movimientos).";
    public const string NoAplicaCambio = "Una pata de cambio de moneda se registra con \"Transferir\" en Caja y después se concilia.";
    public const string NoAplicaAnulada = "La partida está anulada.";
    public const string NoAplicaConciliada = "La partida ya está conciliada con un movimiento de Caja.";
    public const string NoAplicaRealizada = "Solo se registran en Caja las partidas pendientes o los registros fuera de Caja.";

    /// <summary>Por qué la partida no se puede registrar en Caja (null: se puede).</summary>
    public static string? MotivoNoAplica(Partida p) =>
        p.Rubro == RubroPartida.CambioMoneda ? NoAplicaCambio
        : p.Estado == EstadoPartida.Anulada ? NoAplicaAnulada
        : p.MovimientoCajaId is not null ? NoAplicaConciliada
        : p.Estado == EstadoPartida.Pendiente || PartidaRules.EsRegistroFueraDeCaja(p.Estado, p.MovimientoCajaId, p.FueraDeCaja) ? null
        : NoAplicaRealizada;

    /// <summary>"Contabilidad · Gastos operativos: Alquiler" (identifica en Caja que el movimiento salió de Contabilidad).</summary>
    public static string Concepto(Partida p)
    {
        var texto = $"{PrefijoConcepto}{PartidaRules.Etiqueta(p.Rubro)}: {p.Concepto}";
        return texto.Length <= 500 ? texto : texto[..499] + "…";
    }

    public static async Task<IResult> Registrar(Guid id, RegistrarEnCajaRequest r, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var p = await db.Partidas.AsNoTracking().WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (p is null) return Results.NotFound();
        if (!PermisosMatriz.DesdeClaims(user).Puede("caja", "crear"))
            return Results.Json(new { message = SinPermisoCaja }, statusCode: StatusCodes.Status403Forbidden);
        if (MotivoNoAplica(p) is { } motivo) return Results.Conflict(new { message = motivo });
        var hoy = FechaArgentina.Hoy();
        var fecha = r.Fecha ?? hoy;
        var e = new Dictionary<string, string[]>();
        if (fecha > hoy) e["fecha"] = ["La fecha real no puede ser futura."];
        else if (fecha.Year < 2000) e["fecha"] = ["Ingresá una fecha válida."];
        if (r.Cotizacion is <= 0) e["cotizacion"] = ["La cotización debe ser mayor que cero."];
        if (!r.Confirmo) e["confirmo"] = ["Confirmá el registro en Caja (confirmo = true)."];
        if (e.Count > 0) return Results.ValidationProblem(e);

        var sucursalId = user.SucursalId()!.Value;
        var tipo = PartidaRules.MovimientoCoherente(p.Tipo);
        // Hoy: la hora actual (como Caja). Un día pasado: el mediodía de ese día en Argentina.
        DateTimeOffset? cuando = fecha == hoy ? null : FlujoDiarioService.InicioDia(fecha).AddHours(12);
        var pedido = new PedidoMovimientoManual(tipo, p.Importe, Concepto(p), r.CuentaCajaId, p.Moneda,
            p.Moneda == MonedaCaja.ARS ? r.Cotizacion ?? p.Cotizacion : null, cuando);

        Partida? conciliada = null;
        var resultado = await MovimientoManualService.Registrar(db, user, sucursalId, pedido, async movimiento =>
        {
            // Dentro de la transacción: la partida se relee (otro usuario pudo conciliarla mientras tanto).
            var partida = await db.Partidas.WhereVisibleParaUsuario(user).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (partida is null) return "La partida ya no existe.";
            if (MotivoNoAplica(partida) is { } ahora) return ahora;
            var eraFuera = partida.FueraDeCaja;
            partida.MovimientoCajaId = movimiento.Id; partida.FechaReal = fecha;
            partida.Estado = EstadoPartida.Realizada; partida.FueraDeCaja = false;
            ContabilidadEndpoints.Auditar(db, user, "Registrar en Caja", partida.Id.ToString(), new
            {
                partidaId = partida.Id, movimientoCajaId = movimiento.Id, tipo = movimiento.Tipo.ToString(), moneda = movimiento.MonedaCobro.ToString(),
                importe = movimiento.ImporteMonedaCobro, cuentaCajaId = movimiento.CuentaCajaId, fecha, eraRegistroFueraDeCaja = eraFuera
            });
            conciliada = partida;
            return null;
        }, ct);
        if (resultado.Falla is { } falla) return CajaEndpoints.RespuestaFalla(falla, resultado.Mensaje!, resultado.Campo);
        var m = resultado.Movimiento!;
        return Results.Ok(new
        {
            partida = ContabilidadEndpoints.PartidaDto(conciliada!, hoy),
            movimiento = new { m.Id, m.Fecha, m.Tipo, moneda = m.MonedaCobro, importe = m.ImporteMonedaCobro, m.Monto, m.CotizacionAplicada, m.Concepto, m.CuentaCajaId, cuentaNombre = resultado.CuentaNombre }
        });
    }
}
