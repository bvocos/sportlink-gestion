namespace Api.Features.Contabilidad;

/// <summary>
/// Una fórmula del módulo, explicada una sola vez. La pantalla (tooltips ⓘ, página "Fórmulas y enlaces"),
/// la respuesta del flujo (formulaId de cada columna) y los tests leen de acá.
/// </summary>
/// <param name="EquivalentePlanilla">Hoja y columna de "SPORTLINK | Flujo de Fondos" que reemplaza.</param>
/// <param name="DiferenciaConPlanilla">Qué cambia respecto de la planilla, si algo cambia.</param>
/// <param name="DeApoyo">true = no es una columna ni un indicador del flujo: explica una regla que usan otras fórmulas.</param>
public sealed record FormulaContable(
    string Id, string Nombre, string Explicacion, string Expresion, string Fuentes, string Ejemplo,
    string EquivalentePlanilla, string? DiferenciaConPlanilla = null, bool DeApoyo = false);

/// <summary>Columna de la respuesta del flujo diario. Clave = nombre de la propiedad en cada moneda de cada fila.</summary>
public sealed record ColumnaFlujoMeta(string Clave, string Etiqueta, string Grupo, string FormulaId,
    SentidoColumna? Sentido = null, bool SoloConProyectadas = false, bool SoloReal = false);

/// <summary>Indicador (tarjeta) del flujo diario.</summary>
public sealed record IndicadorMeta(string Clave, string Etiqueta, string FormulaId);

/// <summary>Mapa de enlaces: de dónde sale cada columna del flujo.</summary>
public sealed record EnlaceContable(string Columna, string Etiqueta, string Tramo, string Fuente, string Filtro,
    string FormulaId, string EquivalentePlanilla);

public static class FormulasContables
{
    /// <summary>Para reglas que la planilla "SPORTLINK | Flujo de Fondos" no tenía: se dice explícitamente, sin inventar columnas.</summary>
    public const string SinEquivalente = "Sin equivalente en la planilla (regla nueva del sistema).";

    public static readonly IReadOnlyList<FormulaContable> Todas =
    [
        new("F-01", "Equivalente en la otra moneda",
            "Cada partida se carga en su moneda. Si es en pesos y tiene cotización, se calcula cuánto representa en dólares. Es solo informativo: el flujo nunca convierte una moneda en la otra.",
            "Equivalente USD = importe en pesos ÷ cotización (si la partida es en dólares, el equivalente es el mismo importe)",
            "Partida: Importe, Moneda y Cotización.",
            "ARS 340.000 con cotización 1.250 → US$ 272,00.",
            "Columna \"Importe ARS\" de cada hoja de origen: =USD × TC (Financiamiento!H, Ventas confirmadas!L, Deudores!I, Gastos importación!G, Salidas bancarias!I, Gastos operativos!G, Impuestos!H; en Impuestos es =USD × TC + ARS directo).",
            "La planilla pasaba dólares a pesos (USD × TC); acá se informa el equivalente en dólares de un importe en pesos (ARS ÷ cotización) y no entra en ningún saldo.",
            DeApoyo: true),
        new("F-02", "Total en pesos de una partida",
            "Lo que la partida suma en la columna de pesos: su importe si está en pesos, cero si está en dólares.",
            "Total ARS = importe si Moneda = ARS; 0 si no",
            "Partida: Importe y Moneda.",
            "ARS 340.000 → 340.000 en pesos y 0 en dólares.",
            "Columna \"Total ARS\" de cada hoja de origen: =SI(moneda=\"USD\";0;SI(moneda=\"ARS\";importe ARS;0)). Financiamiento!I e Impuestos!I suman además el importe ARS directo.",
            DeApoyo: true),
        new("F-03", "Total en dólares de una partida",
            "Lo que la partida suma en la columna de dólares: su importe si está en dólares, cero si está en pesos.",
            "Total USD = importe si Moneda = USD; 0 si no",
            "Partida: Importe y Moneda.",
            "US$ 1.087,40 → 1.087,40 en dólares y 0 en pesos.",
            "Columna \"Total USD\" de cada hoja de origen: =SI(moneda=\"ARS\";\" \";SI(moneda=\"USD\";importe USD;0)) (Financiamiento!J, Ventas confirmadas!N, Deudores!K, Gastos importación!I, Salidas bancarias!K, Gastos operativos!I, Impuestos!J).",
            "La planilla dejaba un espacio (\" \") en vez de cero para las partidas en pesos; acá es 0.",
            DeApoyo: true),
        new("F-04", "Tipo de la partida según el rubro",
            "El rubro define si la partida es un ingreso o un egreso; no se elige aparte.",
            "Ingreso = Financiamiento, Cobros de ventas, Ventas proyectadas · Egreso = el resto",
            "Partida: Rubro.",
            "Rubro Impuestos → egreso.",
            "Listas (rubros) / Partidas (tipo)",
            "La hoja Listas se perdió; los rubros quedan fijos en el sistema y los conceptos se autocompletan con los ya usados.",
            DeApoyo: true),
        new("F-05", "Monto del día por rubro y moneda",
            "Para cada día, rubro y moneda se suma todo lo que corresponde a esa celda: lo real que salió de Caja (días pasados y hoy) o lo previsto que todavía no ocurrió (hoy y días futuros).",
            "Celda = Σ importes del rubro, en esa moneda, con esa fecha (según F-12)",
            "Real: movimientos de Caja vinculados a una partida de ese rubro, por la moneda de la caja. Previsto: partidas pendientes de ese rubro, por fecha prevista.",
            "15/12, Gastos operativos: partida de ARS 340.000 → 340.000 en la columna de pesos; nada en dólares.",
            "Flujo diario!C:V, una columna por rubro y moneda: =SUMIFS(hoja!Total, hoja!Fecha, fecha del día). Financiamiento (C/D), Ventas confirmadas (E/F), Deudores (G/H, por fecha de cobro), Ventas proyectadas (K/L), Gastos importación (M/N), Salidas bancarias (O/P), Gastos operativos (Q/R), Impuestos (S/T), Otros egresos (U/V).",
            "Defecto H-1: Flujo diario!Q lee 'Gastos operativos'!D (Importe USD) en vez de H (Total ARS): cuenta como pesos los dólares y no descuenta los ARS 340.000 del 15/12. Con la fórmula correcta el saldo final en pesos pasa de +216.161,52 a −122.751,08. Acá cada moneda suma solo su total."),
        new("F-06", "Total ingresos confirmados",
            "Todo lo que entra en el día, en esa moneda, sin contar las ventas proyectadas. Los movimientos de Caja sin rubro y los cambios de moneda suman acá si el neto del día es positivo.",
            "Ingresos = Financiamiento + Cobros de ventas + (Cambio de moneda y transferencias, si > 0) + (Otros movimientos de Caja, si > 0)",
            "Columnas de ingreso del mismo día y moneda.",
            "Financiamiento 0 + Cobros 2.500 + Otros movimientos 100 → 2.600.",
            "Flujo diario!I:J: =SUMA(C,E,G) en pesos y =SUMA(D,F,H) en dólares (financiamiento + ventas confirmadas + deudores; las proyectadas no entran).",
            "La planilla no tenía movimientos de Caja sin rubro ni cambios de moneda; acá suman a ingresos cuando su neto del día es positivo."),
        new("F-07", "Total egresos",
            "Todo lo que sale en el día, en esa moneda.",
            "Egresos = Gastos de importación + Salidas bancarias + Gastos operativos + Impuestos + Otros egresos + (Cambio de moneda y transferencias, si < 0, en positivo) + (Otros movimientos de Caja, si < 0, en positivo)",
            "Columnas de egreso del mismo día y moneda.",
            "Gastos operativos 340.000 + Impuestos 60.000 → 400.000.",
            "Flujo diario!W:X: =SUMA(M,O,Q,S,U) en pesos y =SUMA(N,P,R,T,V) en dólares.",
            "Acá se suman también, en positivo, los movimientos de Caja sin rubro y los cambios de moneda cuando su neto del día es negativo (la planilla no los tenía)."),
        new("F-08", "Neto del día",
            "Lo que cambia la caja de esa moneda en el día.",
            "Neto = Total ingresos confirmados − Total egresos",
            "F-06 y F-07 del mismo día y moneda.",
            "Ingresos 2.600 − Egresos 400 → 2.200.",
            "Flujo diario!Y:Z: ingresos − egresos (I − W en pesos, J − X en dólares)."),
        new("F-09", "Saldo final",
            "Saldo de caja al cierre del día, en esa moneda. Arranca en el saldo inicial (F-13) y acumula el neto de cada día.",
            "Saldo final = saldo final del día anterior + neto del día",
            "F-13 para el primer día del rango; F-08 de cada día.",
            "Saldo anterior 10.000 + neto 2.200 → 12.200.",
            "Flujo diario!AA:AB: primera fila = saldo inicial (E2 en pesos, F2 en dólares) + neto; las siguientes = saldo anterior + neto.",
            "La planilla mezclaba lo real con lo previsto en el mismo saldo; acá cada día es real o previsto según F-12."),
        new("F-10", "Saldo con proyectadas",
            "Igual que el saldo final, pero sumando además las ventas proyectadas (que todavía no son seguras).",
            "Saldo con proyectadas = saldo con proyectadas del día anterior + neto del día + ventas proyectadas del día",
            "F-09 y la columna Ventas proyectadas (solo partidas pendientes del rubro Ventas proyectadas).",
            "Saldo con proyectadas anterior 12.000 + neto 2.200 + proyectadas 5.000 → 19.200.",
            "Flujo diario!AC:AD: = saldo proyectado anterior + neto + ventas proyectadas del día (K en pesos, L en dólares)."),
        new("F-11", "Estado de caja",
            "Semáforo de cada día, por moneda y para las dos líneas de saldo (confirmado y con proyectadas).",
            "SIN CAJA si saldo < 0 · MÍNIMO si saldo < mínimo configurado de esa moneda · OK en otro caso",
            "F-09 o F-10, y los mínimos de caja de Configuración (sin mínimo configurado, MÍNIMO no aplica).",
            "Saldo en dólares −50 → SIN CAJA; saldo en pesos 80.000 con mínimo 100.000 → MÍNIMO.",
            "Flujo diario!AE: =SI(AA<0;\"SIN CAJA\";SI(AA<$I$2;\"MÍNIMO\";\"OK\")).",
            "La planilla solo evalúa los pesos y solo el saldo confirmado (un saldo negativo en dólares no se marcaba), y el mínimo ($I$2) está vacío. Acá hay estado por moneda, para las dos líneas de saldo, con un mínimo configurable por moneda."),
        new("F-12", "Real y previsto, con corte en hoy",
            "Los días pasados muestran solo lo que realmente pasó por Caja. Los días futuros muestran solo lo previsto. Hoy muestra lo real hasta ahora más lo previsto para hoy que todavía no se realizó.",
            "Día < hoy → real · Día = hoy → real + previsto pendiente · Día > hoy → previsto",
            "Real: movimientos de Caja. Previsto: partidas pendientes y cuotas con saldo pendiente.",
            "Una partida conciliada no suma como prevista: la representa su movimiento de Caja. Una anulada no suma nunca.",
            SinEquivalente,
            "Corrige el defecto de la planilla, que mezclaba real y previsto en el mismo saldo."),
        new("F-13", "Saldo inicial desde Caja",
            "El saldo con el que arranca el rango sale de Caja: todo lo que entró menos todo lo que salió antes del primer día, por moneda de la caja. No se carga a mano.",
            "Saldo inicial = Σ ingresos − Σ retiros de Caja con fecha anterior a 'desde', por moneda",
            "Movimientos de Caja de la sucursal (todas las cajas), por la moneda de su caja, en el importe de esa moneda.",
            "Ingresos USD 50.000 − retiros USD 38.000 antes del 1/12 → saldo inicial US$ 12.000.",
            "Flujo diario!E2 (pesos, vacío) y F2 (dólares, US$ 6.120,00 al 29/10/2026), cargados a mano.",
            "En la planilla el saldo inicial se tipeaba; acá sale de Caja."),
        new("F-14", "Vencidas",
            "Previstas con fecha anterior a hoy que no se realizaron (partidas pendientes y cuotas impagas). No entran al flujo salvo que se elija sumarlas en hoy.",
            "Vencido = previstas con fecha < hoy y sin realizar · con 'incluir vencidos en hoy' se suman en la fila de hoy",
            "Partidas pendientes con fecha < hoy; cuotas con saldo pendiente y vencimiento < hoy (venta no cancelada).",
            "Cuota de US$ 500 vencida el 10/12 → panel Vencido; con el interruptor activo suma 500 en Cobros de ventas de hoy.",
            SinEquivalente),
        new("F-15", "Conciliación partida ↔ movimiento de Caja",
            "Una partida pasa a realizada solo cuando se la vincula con el movimiento real de Caja que la cumplió: misma moneda y mismo sentido (ingreso con ingreso, egreso con retiro). Un movimiento concilia a lo sumo una partida.",
            "Realizada ⇔ tiene movimiento de Caja vinculado · candidatos: misma moneda, mismo sentido, mismo importe, ±7 días, sin vincular",
            "Partida: Moneda, Tipo, Importe, Fecha. Movimiento de Caja: moneda de la caja, Tipo, importe en esa moneda, fecha.",
            "Partida egreso ARS 340.000 del 15/12 ↔ retiro ARS 340.000 del 16/12 de Efectivo pesos.",
            SinEquivalente,
            "La planilla marcaba lo realizado a mano y podía contarlo dos veces.",
            DeApoyo: true),
        new("F-16", "Cambio de moneda y transferencias entre cajas",
            "Las transferencias entre cajas de la misma moneda no cambian el total de esa moneda (las dos patas se netean). Si son de monedas distintas, cada pata afecta solo a su moneda: así se ve el cambio de dólares a pesos sin duplicarlo.",
            "Celda = Σ ingresos − Σ retiros de las patas de transferencia del día, por moneda de la caja",
            "Movimientos de Caja con transferencia entre cajas (TransferenciaCajaId).",
            "Cambio de US$ 1.000 a ARS 1.250.000: −1.000 en dólares y +1.250.000 en pesos.",
            SinEquivalente),
        new("F-17", "Otros movimientos de Caja",
            "Ingresos y retiros manuales de Caja que no están vinculados a ninguna partida ni a ventas: se muestran para que el saldo cierre con Caja.",
            "Celda = Σ ingresos − Σ retiros manuales del día sin partida ni venta, por moneda de la caja",
            "Movimientos de Caja sin venta, cuota, cobro, transferencia ni partida vinculada.",
            "Retiro manual de ARS 20.000 sin conciliar → −20.000 en pesos.",
            SinEquivalente),
        new("F-18", "Cobros de ventas (incluye cuotas)",
            "Lo real son los cobros que ya entraron a Caja (entregas, saldos y cuotas). Lo previsto son las cuotas con saldo pendiente, por fecha de vencimiento y en dólares, más las partidas de cobro cargadas a mano. Si una partida apunta a una cuota, manda la partida y la cuota no se suma aparte.",
            "Real: Σ movimientos con venta, cuota o cobro · Previsto: Σ (importe pactado − pagado) de cuotas pendientes + Σ partidas Cobros de ventas",
            "Movimientos de Caja con VentaId, CuotaId o CobroVentaId; cuotas Pendiente / PagadaParcial / Vencida con saldo > 0 de ventas no canceladas; partidas del rubro Cobros de ventas.",
            "Cuota de US$ 800 con US$ 300 pagados que vence el 20/12 → 500 en dólares el 20/12.",
            "Flujo diario!E:F (Ventas confirmadas, desde Ventas confirmadas!N) y G:H (Deudores, por fecha de cobro, desde Deudores!K), con la regla de F-05.",
            "Las cuotas ya no se copian a la planilla: se leen del sistema."),
        new("F-19", "Gastos registrados (no pasan por Caja)",
            "El módulo Gastos actual no genera movimientos de Caja, así que sus importes no se suman a ningún saldo. Se informan aparte, con el total del rango, hasta decidir cómo integrarlos.",
            "Informativo = Σ importes de Gastos con fecha dentro del rango",
            "Gastos de la sucursal (módulo Gastos), por fecha.",
            "Tres gastos por 150.000 en total en diciembre → fila informativa 150.000; el saldo no cambia.",
            SinEquivalente,
            "Punto abierto: integrar Gastos con Caja o con partidas en una fase siguiente."),
        new("F-20", "Indicadores del rango",
            "Resumen por moneda: saldo de hoy, saldo más bajo del rango y su fecha, cantidad de días SIN CAJA, y lo previsto para los próximos 7 días (hoy incluido).",
            "Saldo de hoy = F-09 de hoy · Mínimo = menor F-09 del rango · Días SIN CAJA = días con F-09 < 0 · Próximos 7 días = Σ previsto de hoy a hoy + 6",
            "Filas del flujo diario y partidas / cuotas previstas.",
            "Saldos en dólares 1.200, −50, 300 → mínimo −50 (con su fecha) y 1 día SIN CAJA.",
            "No existía en la planilla: la planilla no resumía el rango en indicadores.")
    ];

    public static readonly IReadOnlyList<ColumnaFlujoMeta> Columnas =
    [
        new(nameof(ColumnaFlujo.Financiamiento), PartidaRules.Etiqueta(ColumnaFlujo.Financiamiento), "Ingresos", "F-05", SentidoColumna.Ingreso),
        new(nameof(ColumnaFlujo.CobroVenta), PartidaRules.Etiqueta(ColumnaFlujo.CobroVenta), "Ingresos", "F-18", SentidoColumna.Ingreso),
        new(nameof(ColumnaFlujo.VentaProyectada), PartidaRules.Etiqueta(ColumnaFlujo.VentaProyectada), "Ingresos", "F-10", SentidoColumna.Ingreso, SoloConProyectadas: true),
        new(nameof(ColumnaFlujo.GastoImportacion), PartidaRules.Etiqueta(ColumnaFlujo.GastoImportacion), "Egresos", "F-05", SentidoColumna.Egreso),
        new(nameof(ColumnaFlujo.SalidaBancaria), PartidaRules.Etiqueta(ColumnaFlujo.SalidaBancaria), "Egresos", "F-05", SentidoColumna.Egreso),
        new(nameof(ColumnaFlujo.GastoOperativo), PartidaRules.Etiqueta(ColumnaFlujo.GastoOperativo), "Egresos", "F-05", SentidoColumna.Egreso),
        new(nameof(ColumnaFlujo.Impuesto), PartidaRules.Etiqueta(ColumnaFlujo.Impuesto), "Egresos", "F-05", SentidoColumna.Egreso),
        new(nameof(ColumnaFlujo.OtroEgreso), PartidaRules.Etiqueta(ColumnaFlujo.OtroEgreso), "Egresos", "F-05", SentidoColumna.Egreso),
        new(nameof(ColumnaFlujo.CambioMonedaYTransferencias), PartidaRules.Etiqueta(ColumnaFlujo.CambioMonedaYTransferencias), "Movimientos de Caja", "F-16", SentidoColumna.Mixto, SoloReal: true),
        new(nameof(ColumnaFlujo.OtrosMovimientosCaja), PartidaRules.Etiqueta(ColumnaFlujo.OtrosMovimientosCaja), "Movimientos de Caja", "F-17", SentidoColumna.Mixto, SoloReal: true),
        new("totalIngresosConfirmados", "Total ingresos", "Totales", "F-06"),
        new("totalEgresos", "Total egresos", "Totales", "F-07"),
        new("netoDia", "Neto del día", "Totales", "F-08"),
        new("saldoFinal", "Saldo final", "Saldos", "F-09"),
        new("saldoConProyectadas", "Saldo con proyectadas", "Saldos", "F-10"),
        new("estado", "Estado", "Estado", "F-11"),
        new("estadoConProyectadas", "Estado con proyectadas", "Estado", "F-11"),
        new("esReal", "Real / previsto", "Día", "F-12")
    ];

    public static readonly IReadOnlyList<IndicadorMeta> Indicadores =
    [
        new("saldoInicial", "Saldo inicial", "F-13"),
        new("saldoHoy", "Saldo de hoy", "F-20"),
        new("saldoMinimo", "Saldo mínimo del rango", "F-20"),
        new("diasSinCaja", "Días SIN CAJA", "F-20"),
        new("vencidos", "Vencido", "F-14"),
        new("proximos7Dias", "Próximos 7 días", "F-20"),
        new("gastosRegistrados", "Gastos registrados (no pasan por Caja)", "F-19")
    ];

    public static readonly IReadOnlyList<EnlaceContable> Enlaces =
    [
        new(nameof(ColumnaFlujo.Financiamiento), PartidaRules.Etiqueta(ColumnaFlujo.Financiamiento), "Previsto", "Partidas", "Rubro Financiamiento, pendientes, por fecha prevista y moneda", "F-05", "Flujo diario!C:D (desde Financiamiento!I:J)"),
        new(nameof(ColumnaFlujo.Financiamiento), PartidaRules.Etiqueta(ColumnaFlujo.Financiamiento), "Real", "Caja", "Movimientos conciliados con una partida de Financiamiento, por moneda de la caja", "F-05", "Flujo diario!C:D (desde Financiamiento!I:J)"),
        new(nameof(ColumnaFlujo.CobroVenta), PartidaRules.Etiqueta(ColumnaFlujo.CobroVenta), "Previsto", "Cuotas", "Con saldo pendiente (pactado − pagado > 0), Pendiente / PagadaParcial / Vencida, venta no cancelada, por vencimiento, en USD", "F-18", "Flujo diario!E:F (Ventas confirmadas) y G:H (Deudores, por fecha de cobro)"),
        new(nameof(ColumnaFlujo.CobroVenta), PartidaRules.Etiqueta(ColumnaFlujo.CobroVenta), "Previsto", "Partidas", "Rubro Cobros de ventas, pendientes (si apunta a una cuota, reemplaza a la cuota)", "F-18", "Flujo diario!E:F (Ventas confirmadas) y G:H (Deudores, por fecha de cobro)"),
        new(nameof(ColumnaFlujo.CobroVenta), PartidaRules.Etiqueta(ColumnaFlujo.CobroVenta), "Real", "Caja", "Movimientos con venta, cuota o cobro de saldo (y partidas conciliadas de cobros o ventas proyectadas)", "F-18", "Flujo diario!E:F (Ventas confirmadas) y G:H (Deudores, por fecha de cobro)"),
        new(nameof(ColumnaFlujo.VentaProyectada), PartidaRules.Etiqueta(ColumnaFlujo.VentaProyectada), "Previsto", "Partidas", "Rubro Ventas proyectadas, pendientes; solo en la línea con proyectadas", "F-10", "Flujo diario!K:L"),
        new(nameof(ColumnaFlujo.GastoImportacion), PartidaRules.Etiqueta(ColumnaFlujo.GastoImportacion), "Previsto / Real", "Partidas / Caja", "Rubro Gastos de importación (camión, nacionalización, despachante, flete, seguro)", "F-05", "Flujo diario!M:N (Total USD en Gastos importación!I)"),
        new(nameof(ColumnaFlujo.SalidaBancaria), PartidaRules.Etiqueta(ColumnaFlujo.SalidaBancaria), "Previsto / Real", "Partidas / Caja", "Rubro Salidas bancarias (retiros, movimientos de banco, devolución de préstamos)", "F-05", "Flujo diario!O:P (Total USD en Salidas bancarias!K)"),
        new(nameof(ColumnaFlujo.GastoOperativo), PartidaRules.Etiqueta(ColumnaFlujo.GastoOperativo), "Previsto / Real", "Partidas / Caja", "Rubro Gastos operativos, cada moneda por separado", "F-05", "Flujo diario!Q:R (Q debía leer 'Gastos operativos'!H y leía D: defecto H-1)"),
        new(nameof(ColumnaFlujo.Impuesto), PartidaRules.Etiqueta(ColumnaFlujo.Impuesto), "Previsto / Real", "Partidas / Caja", "Rubro Impuestos", "F-05", "Flujo diario!S:T (desde Impuestos!I:J)"),
        new(nameof(ColumnaFlujo.OtroEgreso), PartidaRules.Etiqueta(ColumnaFlujo.OtroEgreso), "Previsto / Real", "Partidas / Caja", "Rubro Otros egresos", "F-05", "Flujo diario!U:V"),
        new(nameof(ColumnaFlujo.CambioMonedaYTransferencias), PartidaRules.Etiqueta(ColumnaFlujo.CambioMonedaYTransferencias), "Real", "Caja", "Patas de transferencias entre cajas, cada una en su moneda", "F-16", SinEquivalente),
        new(nameof(ColumnaFlujo.OtrosMovimientosCaja), PartidaRules.Etiqueta(ColumnaFlujo.OtrosMovimientosCaja), "Real", "Caja", "Ingresos y retiros manuales sin partida ni venta", "F-17", SinEquivalente),
        new("saldoInicial", "Saldo inicial", "Real", "Caja", "Σ ingresos − retiros anteriores a 'desde', por moneda de la caja", "F-13", "Flujo diario!E2 (pesos) y F2 (dólares), tipeados"),
        new("gastosRegistrados", "Gastos registrados", "Informativo", "Gastos", "Gastos con fecha en el rango (no generan movimientos de Caja)", "F-19", SinEquivalente)
    ];

    public static FormulaContable? Buscar(string id) => Todas.FirstOrDefault(x => x.Id == id);
}
