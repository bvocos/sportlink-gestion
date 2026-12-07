using Api.Shared.Database;

namespace Api.Features.Presupuestos;

public enum MotivoRecontacto { SieteDias, VeinteDias, Reprogramado }

/// <summary>Lo mínimo de un contacto que necesita la regla.</summary>
public sealed record ContactoSeguimiento(DateOnly Fecha, TipoEstadoSeguimiento Tipo, DateOnly? ProximoContacto);

public sealed record EvaluacionSeguimiento(bool Pendiente, bool Cerrado, MotivoRecontacto? Motivo, DateOnly? Vencimiento, int Atraso, bool Atrasado)
{
    public static readonly EvaluacionSeguimiento NoPendiente = new(false, false, null, null, 0, false);
}

/// <summary>Reglas de "a quién recontactar" a los 7 y 20 días de hecho el presupuesto.</summary>
public static class SeguimientoRules
{
    /// <summary>Hitos en días corridos desde la fecha del presupuesto.</summary>
    public static readonly int[] Hitos = [7, 20];

    /// <summary>Un pendiente se marca como atrasado cuando lleva más de estos días vencido.</summary>
    public const int DiasParaAtrasado = 3;

    /// <summary>Días hacia atrás que se incluyen al activar el seguimiento por primera vez.</summary>
    public const int DiasIncluidosAlActivar = 30;

    public static bool EsSeguible(DateOnly fechaPresupuesto, DateOnly? seguimientoDesde) =>
        seguimientoDesde.HasValue && fechaPresupuesto >= seguimientoDesde.Value;

    /// <summary>
    /// Evalúa si el presupuesto hay que recontactarlo hoy.
    /// <paramref name="contactos"/> en orden cronológico (el último es el estado actual).
    /// </summary>
    public static EvaluacionSeguimiento Evaluar(DateOnly fechaPresupuesto, IReadOnlyList<ContactoSeguimiento> contactos, DateOnly hoy)
    {
        var ultimo = contactos.Count > 0 ? contactos[^1] : null;
        if (ultimo is { Tipo: TipoEstadoSeguimiento.Ganado or TipoEstadoSeguimiento.Perdido })
            return EvaluacionSeguimiento.NoPendiente with { Cerrado = true };

        if (ultimo?.ProximoContacto is { } proximo)
            return proximo > hoy ? EvaluacionSeguimiento.NoPendiente : Pendiente(MotivoRecontacto.Reprogramado, proximo, hoy);

        // Se informa solo el mayor hito vencido: contactar después de él satisface a los menores.
        foreach (var hito in Hitos.OrderByDescending(x => x))
        {
            var vencimiento = fechaPresupuesto.AddDays(hito);
            if (hoy < vencimiento) continue;
            if (contactos.Any(c => c.Fecha >= vencimiento)) break;
            return Pendiente(hito == 7 ? MotivoRecontacto.SieteDias : MotivoRecontacto.VeinteDias, vencimiento, hoy);
        }
        return EvaluacionSeguimiento.NoPendiente;
    }

    private static EvaluacionSeguimiento Pendiente(MotivoRecontacto motivo, DateOnly vencimiento, DateOnly hoy)
    {
        var atraso = Math.Max(0, hoy.DayNumber - vencimiento.DayNumber);
        return new EvaluacionSeguimiento(true, false, motivo, vencimiento, atraso, atraso > DiasParaAtrasado);
    }

    public static string MotivoTexto(MotivoRecontacto motivo) => motivo switch
    {
        MotivoRecontacto.SieteDias => "7 días",
        MotivoRecontacto.VeinteDias => "20 días",
        _ => "Reprogramado"
    };

    public static string MotivoClave(MotivoRecontacto motivo) => motivo switch
    {
        MotivoRecontacto.SieteDias => "7",
        MotivoRecontacto.VeinteDias => "20",
        _ => "reprogramado"
    };

    /// <summary>Estados que se crean al activar el seguimiento si la sucursal no tiene ninguno.</summary>
    public static readonly (string Nombre, TipoEstadoSeguimiento Tipo)[] EstadosIniciales =
    [
        ("No contestó", TipoEstadoSeguimiento.Abierto),
        ("Lo está pensando", TipoEstadoSeguimiento.Abierto),
        ("Pidió cambios", TipoEstadoSeguimiento.Abierto),
        ("No está interesado", TipoEstadoSeguimiento.Perdido),
        ("Compró", TipoEstadoSeguimiento.Ganado)
    ];

    public static string NotaVenta(DateOnly fechaVenta) =>
        $"Venta del {fechaVenta.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture)}";
}
