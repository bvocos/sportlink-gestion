using Api.Shared.Database;

namespace Api.Features.Contabilidad;

/// <summary>Columnas del flujo diario: un rubro de partida cada una, más las dos columnas que solo tienen datos reales de Caja.</summary>
public enum ColumnaFlujo
{
    Financiamiento, CobroVenta, VentaProyectada,
    GastoImportacion, SalidaBancaria, GastoOperativo, Impuesto, OtroEgreso,
    CambioMonedaYTransferencias, OtrosMovimientosCaja
}

/// <summary>
/// Sentido de una columna. Ingreso: un importe positivo entra a caja. Egreso: un importe positivo sale de caja.
/// Mixto: el importe es el neto del día (positivo entra, negativo sale).
/// </summary>
public enum SentidoColumna { Ingreso, Egreso, Mixto }

/// <summary>Estado de caja de un día, por moneda y por línea (confirmado / con proyectadas). Ver F-11.</summary>
public enum EstadoCaja { Ok, Minimo, SinCaja }

/// <summary>Reglas puras de partidas y de clasificación del flujo (sin base de datos).</summary>
public static class PartidaRules
{
    public const int MaxConcepto = 200;
    public const int MaxDetalle = 500;
    public const int MaxNota = 1000;
    public const int DiasCandidatos = 7;

    /// <summary>F-04: el tipo (ingreso/egreso) se deriva del rubro.</summary>
    public static TipoPartida TipoDe(RubroPartida rubro) => rubro switch
    {
        RubroPartida.Financiamiento or RubroPartida.CobroVenta or RubroPartida.VentaProyectada => TipoPartida.Ingreso,
        _ => TipoPartida.Egreso
    };

    /// <summary>F-01: equivalente USD informativo. USD = importe; ARS = importe / cotización; sin cotización = null.</summary>
    public static decimal? ImporteUsd(decimal importe, MonedaCaja moneda, decimal? cotizacion) => moneda switch
    {
        MonedaCaja.USD => Redondear(importe),
        MonedaCaja.ARS when cotizacion is > 0 => Redondear(importe / cotizacion.Value),
        _ => null
    };

    /// <summary>Tipo de movimiento de Caja que corresponde a la partida: Ingreso ↔ Ingreso, Egreso ↔ Retiro.</summary>
    public static TipoMovimiento MovimientoCoherente(TipoPartida tipo) =>
        tipo == TipoPartida.Ingreso ? TipoMovimiento.Ingreso : TipoMovimiento.Retiro;

    /// <summary>
    /// Si la partida suma como prevista. Pendiente sí; Anulada nunca; Realizada no (la representa su movimiento),
    /// salvo que el movimiento se haya borrado (por ejemplo al editar una venta): entonces vuelve a lo previsto.
    /// </summary>
    public static bool CuentaComoPrevista(EstadoPartida estado, Guid? movimientoCajaId) =>
        estado == EstadoPartida.Pendiente || estado == EstadoPartida.Realizada && movimientoCajaId is null;

    /// <summary>"Vencida" no se guarda: una partida prevista con fecha anterior a hoy.</summary>
    public static bool EstaVencida(EstadoPartida estado, Guid? movimientoCajaId, DateOnly fecha, DateOnly hoy) =>
        CuentaComoPrevista(estado, movimientoCajaId) && fecha < hoy;

    public static ColumnaFlujo ColumnaPrevista(RubroPartida rubro) => Enum.Parse<ColumnaFlujo>(rubro.ToString());

    /// <summary>
    /// Columna de un movimiento real vinculado a una partida. Una venta proyectada que se concretó ya no es
    /// proyectada: su dinero real cuenta como cobro de venta (ingreso confirmado).
    /// </summary>
    public static ColumnaFlujo ColumnaReal(RubroPartida rubro) =>
        rubro == RubroPartida.VentaProyectada ? ColumnaFlujo.CobroVenta : ColumnaPrevista(rubro);

    /// <summary>
    /// F-05 / F-16 / F-17: clasificación de un movimiento real de Caja.
    /// Prioridad: vinculado a una partida → rubro de la partida; con venta, cuota o cobro → CobroVenta;
    /// pata de transferencia → CambioMonedaYTransferencias; el resto → OtrosMovimientosCaja.
    /// </summary>
    public static ColumnaFlujo ClasificarMovimiento(RubroPartida? rubroPartida, bool tieneVentaCuotaOCobro, bool esTransferencia) =>
        rubroPartida is { } rubro ? ColumnaReal(rubro)
        : tieneVentaCuotaOCobro ? ColumnaFlujo.CobroVenta
        : esTransferencia ? ColumnaFlujo.CambioMonedaYTransferencias
        : ColumnaFlujo.OtrosMovimientosCaja;

    public static SentidoColumna Sentido(ColumnaFlujo columna) => columna switch
    {
        ColumnaFlujo.Financiamiento or ColumnaFlujo.CobroVenta or ColumnaFlujo.VentaProyectada => SentidoColumna.Ingreso,
        ColumnaFlujo.CambioMonedaYTransferencias or ColumnaFlujo.OtrosMovimientosCaja => SentidoColumna.Mixto,
        _ => SentidoColumna.Egreso
    };

    /// <summary>Importe de un movimiento expresado en el sentido de su columna (ver <see cref="SentidoColumna"/>).</summary>
    public static decimal ImporteEnColumna(ColumnaFlujo columna, TipoMovimiento tipo, decimal importe) =>
        Sentido(columna) == SentidoColumna.Egreso
            ? tipo == TipoMovimiento.Retiro ? importe : -importe
            : tipo == TipoMovimiento.Ingreso ? importe : -importe;

    /// <summary>Por qué un movimiento no puede conciliar la partida, o null si puede.</summary>
    public static string? ValidarConciliacion(TipoPartida tipoPartida, MonedaCaja monedaPartida, MonedaCaja monedaCaja,
        TipoMovimiento tipoMovimiento, bool movimientoYaVinculado)
    {
        if (monedaCaja != monedaPartida)
            return $"El movimiento es de una caja en {Nombre(monedaCaja)} y la partida está en {Nombre(monedaPartida)}.";
        if (tipoMovimiento != MovimientoCoherente(tipoPartida))
            return tipoPartida == TipoPartida.Ingreso
                ? "Una partida de ingreso solo se concilia con un ingreso de Caja."
                : "Una partida de egreso solo se concilia con un retiro de Caja.";
        return movimientoYaVinculado ? "Ese movimiento de Caja ya está conciliado con otra partida." : null;
    }

    public static string Nombre(MonedaCaja moneda) => moneda == MonedaCaja.ARS ? "pesos" : "dólares";

    public static string Etiqueta(RubroPartida rubro) => Etiqueta(ColumnaPrevista(rubro));

    public static string Etiqueta(ColumnaFlujo columna) => columna switch
    {
        ColumnaFlujo.Financiamiento => "Financiamiento",
        ColumnaFlujo.CobroVenta => "Cobros de ventas",
        ColumnaFlujo.VentaProyectada => "Ventas proyectadas",
        ColumnaFlujo.GastoImportacion => "Gastos de importación",
        ColumnaFlujo.SalidaBancaria => "Salidas bancarias",
        ColumnaFlujo.GastoOperativo => "Gastos operativos",
        ColumnaFlujo.Impuesto => "Impuestos",
        ColumnaFlujo.OtroEgreso => "Otros egresos",
        ColumnaFlujo.CambioMonedaYTransferencias => "Cambio de moneda y transferencias",
        ColumnaFlujo.OtrosMovimientosCaja => "Otros movimientos de Caja",
        _ => columna.ToString()
    };

    public static string Etiqueta(EstadoCaja estado) => estado switch
    {
        EstadoCaja.SinCaja => "SIN CAJA",
        EstadoCaja.Minimo => "MÍNIMO",
        _ => "OK"
    };

    /// <summary>F-11: SIN CAJA si el saldo es negativo; MÍNIMO si está debajo del mínimo configurado (si lo hay); OK si no.</summary>
    public static EstadoCaja Estado(decimal saldo, decimal? minimo) =>
        saldo < 0 ? EstadoCaja.SinCaja : minimo is { } m && saldo < m ? EstadoCaja.Minimo : EstadoCaja.Ok;

    public static decimal Redondear(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
}
