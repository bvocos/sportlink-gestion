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

    /// <summary>
    /// F-04: el tipo (ingreso/egreso) se deriva del rubro. No aplica a CambioMoneda: cada pata de un cambio guarda su
    /// tipo explícito (ver <see cref="TipoFijo"/>).
    /// </summary>
    public static TipoPartida TipoDe(RubroPartida rubro) => TipoFijo(rubro)
        ?? throw new ArgumentException("Una pata de cambio de moneda no deriva su tipo del rubro: se guarda explícito.", nameof(rubro));

    /// <summary>Tipo que fija el rubro, o null si el rubro no lo fija (CambioMoneda).</summary>
    public static TipoPartida? TipoFijo(RubroPartida rubro) => rubro switch
    {
        RubroPartida.CambioMoneda => null,
        RubroPartida.Financiamiento or RubroPartida.CobroVenta or RubroPartida.VentaProyectada => TipoPartida.Ingreso,
        _ => TipoPartida.Egreso
    };

    /// <summary>Rubros que admiten importe de venta y comisión (F-21).</summary>
    public static bool AdmiteComision(RubroPartida rubro) => rubro is RubroPartida.CobroVenta or RubroPartida.VentaProyectada;

    /// <summary>
    /// F-21: comisión de un cobro, como la planilla (Ventas confirmadas!Comision = Importe de Venta USD − Importe Pagado).
    /// Null si falta alguno de los dos o si lo pagado supera a la venta.
    /// </summary>
    public static decimal? CalcularComision(decimal? importeVenta, decimal? importePagado) =>
        importeVenta is { } v && importePagado is { } p && v >= p ? Redondear(v - p) : null;

    /// <summary>Por qué el importe de venta y la comisión no son válidos para la partida, por campo.</summary>
    public static Dictionary<string, string> ValidarComision(RubroPartida? rubro, decimal? importeVenta, decimal? comision)
    {
        var e = new Dictionary<string, string>();
        if (importeVenta is null && comision is null) return e;
        if (rubro is { } r && !AdmiteComision(r))
        {
            e[importeVenta is not null ? "importeVenta" : "comision"] = "El importe de venta y la comisión solo se cargan en cobros de ventas y ventas proyectadas.";
            return e;
        }
        if (importeVenta is < 0) e["importeVenta"] = "El importe de venta no puede ser negativo.";
        if (comision is < 0) e["comision"] = "La comisión no puede ser negativa.";
        if (comision is not null && importeVenta is null) e["importeVenta"] = "Para cargar una comisión indicá el importe de venta.";
        else if (comision is { } c && importeVenta is { } v && c > v) e["comision"] = "La comisión no puede superar el importe de venta.";
        return e;
    }

    /// <summary>"venta USD 6.100, cobrado USD 850, comisión USD 850" (detalle de una celda).</summary>
    public static string? TextoComision(decimal? importeVenta, decimal? comision, decimal cobrado, MonedaCaja monedaCobrado, bool realizado = true)
    {
        if (importeVenta is null && comision is null) return null;
        var ar = System.Globalization.CultureInfo.GetCultureInfo("es-AR");
        string M(MonedaCaja m, decimal v) => $"{m} {v.ToString("#,##0.##", ar)}";
        var partes = new List<string>();
        if (importeVenta is { } v) partes.Add($"venta {M(MonedaCaja.USD, v)}");
        partes.Add($"{(realizado ? "cobrado" : "a cobrar")} {M(monedaCobrado, cobrado)}");
        if (comision is { } c) partes.Add($"comisión {M(MonedaCaja.USD, c)}");
        return string.Join(", ", partes);
    }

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
    /// Un registro fuera de Caja (F-19) nunca: es un hecho que ya pasó y no pasó por Caja.
    /// </summary>
    public static bool CuentaComoPrevista(EstadoPartida estado, Guid? movimientoCajaId, bool fueraDeCaja = false) =>
        estado == EstadoPartida.Pendiente || estado == EstadoPartida.Realizada && movimientoCajaId is null && !fueraDeCaja;

    /// <summary>"Vencida" no se guarda: una partida prevista con fecha anterior a hoy.</summary>
    public static bool EstaVencida(EstadoPartida estado, Guid? movimientoCajaId, DateOnly fecha, DateOnly hoy, bool fueraDeCaja = false) =>
        CuentaComoPrevista(estado, movimientoCajaId, fueraDeCaja) && fecha < hoy;

    /// <summary>Registro fuera de Caja (F-19): realizada, sin movimiento y marcada. No entra al flujo.</summary>
    public static bool EsRegistroFueraDeCaja(EstadoPartida estado, Guid? movimientoCajaId, bool fueraDeCaja) =>
        fueraDeCaja && estado == EstadoPartida.Realizada && movimientoCajaId is null;

    /// <summary>
    /// Columna de una partida prevista: la de su rubro. Las patas de un cambio de moneda van a
    /// "Cambio de moneda y transferencias", igual que las transferencias reales de Caja (F-22).
    /// </summary>
    public static ColumnaFlujo ColumnaPrevista(RubroPartida rubro) =>
        rubro == RubroPartida.CambioMoneda ? ColumnaFlujo.CambioMonedaYTransferencias : Enum.Parse<ColumnaFlujo>(rubro.ToString());

    /// <summary>
    /// Importe de una partida prevista en el sentido de su columna. Las columnas de ingreso y de egreso llevan el
    /// importe en positivo; una pata de cambio (columna mixta) va firmada por su tipo: ingreso +, egreso − (F-22).
    /// </summary>
    public static decimal ImportePrevisto(RubroPartida rubro, TipoPartida tipo, decimal importe) =>
        rubro == RubroPartida.CambioMoneda && tipo == TipoPartida.Egreso ? -importe : importe;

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

    /// <summary>
    /// Por qué un movimiento no puede conciliar la partida, o null si puede. Las patas de un cambio de moneda solo
    /// concilian con patas de transferencias entre cajas; las demás partidas, nunca con una transferencia (F-15, F-22).
    /// </summary>
    public static string? ValidarConciliacion(TipoPartida tipoPartida, MonedaCaja monedaPartida, MonedaCaja monedaCaja,
        TipoMovimiento tipoMovimiento, bool movimientoYaVinculado, bool esTransferencia = false, bool esCambioMoneda = false)
    {
        if (esCambioMoneda && !esTransferencia)
            return "Una pata de cambio de moneda solo se concilia con una pata de transferencia entre cajas (Transferir en Caja).";
        if (!esCambioMoneda && esTransferencia)
            return "Una transferencia entre cajas solo se concilia con una partida de cambio de moneda.";
        if (monedaCaja != monedaPartida)
            return $"El movimiento es de una caja en {Nombre(monedaCaja)} y la partida está en {Nombre(monedaPartida)}.";
        if (tipoMovimiento != MovimientoCoherente(tipoPartida))
            return tipoPartida == TipoPartida.Ingreso
                ? "Una partida de ingreso solo se concilia con un ingreso de Caja."
                : "Una partida de egreso solo se concilia con un retiro de Caja.";
        return movimientoYaVinculado ? "Ese movimiento de Caja ya está conciliado con otra partida." : null;
    }

    public static string Nombre(MonedaCaja moneda) => moneda == MonedaCaja.ARS ? "pesos" : "dólares";

    public static string Etiqueta(RubroPartida rubro) =>
        rubro == RubroPartida.CambioMoneda ? "Cambio de moneda" : Etiqueta(ColumnaPrevista(rubro));

    /// <summary>Tolerancia de centavos para que el importe de un movimiento de Caja "coincida" con el de la partida.</summary>
    public const decimal ToleranciaConciliacion = 0.01m;

    public static bool ImportesCoinciden(decimal partida, decimal movimiento) => Math.Abs(partida - movimiento) <= ToleranciaConciliacion;

    /// <summary>Texto que queda en la nota de una partida conciliada con un importe distinto.</summary>
    public static string NotaDiferencia(MonedaCaja moneda, decimal partida, decimal movimiento)
    {
        var ar = System.Globalization.CultureInfo.GetCultureInfo("es-AR");
        return $"Conciliada con diferencia de {moneda} {(movimiento - partida).ToString("N2", ar)} (partida {partida.ToString("N2", ar)}, Caja {movimiento.ToString("N2", ar)}).";
    }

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
