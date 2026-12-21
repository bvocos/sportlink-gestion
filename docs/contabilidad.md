# Contabilidad (Fase 1): partidas y flujo diario

Reemplaza la planilla "SPORTLINK | Flujo de Fondos" para una sucursal. Arranca por San Francisco.

## Qué hace

- **Partidas:** ingresos y egresos previstos que no salen de Ventas ni de Cuotas. Algunos ejemplos son financiamiento, gastos de importación, salidas bancarias, gastos operativos, impuestos, otros egresos y ventas proyectadas. Cada partida tiene rubro, fecha prevista, concepto, moneda e importe. La cotización es opcional y el equivalente en dólares es solo informativo.
- **Conciliación:** cuando la partida pasa por Caja, se vincula con el movimiento real y queda Realizada. Cada movimiento concilia una sola partida.
- **Flujo diario:** una fila por día, en pesos y en dólares por separado, sin convertir nunca una moneda en la otra. Muestra:
  - las columnas por rubro;
  - las columnas de Caja: cambio de moneda y transferencias, y otros movimientos;
  - los totales, el neto y el saldo final;
  - el saldo con ventas proyectadas;
  - el estado SIN CAJA / MÍNIMO / OK, por moneda;
  - los indicadores y el panel de vencidos.
- **Fórmulas y enlaces:** cómo se calcula cada número, de dónde sale y a qué hoja y columna de la planilla corresponde. El catálogo completo (F-01 a F-20) está en esa pantalla y en el ⓘ de cada columna. Este documento no lo repite. El código fuente es `backend/src/Api/Features/Contabilidad/FormulasContables.cs`.
- **Configuración:** el mínimo de caja de cada moneda.

Los datos reales salen de Caja. Ventas, Cuotas y Caja no cambian: el módulo solo lee de ellos y no carga nada dos veces.

## Cómo se activa por sucursal

1. Como Administrador, en **Sucursales**, editar la sucursal y prender **"Contabilidad (flujo de fondos)"**. Por API es `PUT /api/sucursales/{id}` con `usaContabilidad: true`. Viene apagado en todas.
2. En **Usuarios**, dar las acciones del módulo **Contabilidad** (grupo Finanzas):
   - `ver`, `crear`, `editar`, `conciliar`, `exportar`;
   - `eliminar` y `configurar`, que son sensibles.

   Ningún perfil lo trae. El Administrador lo ve siempre.

Con el flag apagado, todo `/api/contabilidad/*` responde 404 y el menú no aparece.

## Real y previsto, con corte en hoy

- **Días pasados:** solo lo real, es decir los movimientos de Caja por la moneda de su caja.
- **Hoy:** lo real hasta ahora más lo previsto para hoy que todavía no se realizó.
- **Días futuros:** solo lo previsto, que son las partidas pendientes y las cuotas con saldo (en dólares, por vencimiento).
- **Vencidos:** lo previsto con fecha pasada que no se realizó no suma. Aparece en el panel de vencidos, salvo que se elija "Sumar lo vencido en hoy".
- **Saldo inicial:** sale de Caja (todo lo anterior al primer día del rango). No se tipea.

## Decisiones tomadas

- **Borrados en otros módulos:** si se borra una venta, cuota, movimiento, importación o cliente vinculado, la partida queda sin ese vínculo y no se borra. Así Ventas, Cuotas y Caja siguen borrando igual que antes.
- **Partida Realizada sin movimiento:** si se borra su movimiento de Caja, vuelve a contar como prevista.
- **Venta proyectada conciliada:** cuenta como cobro de venta real.
- **Movimientos de Caja:**
  - Un movimiento conciliado va a la columna del rubro de su partida, aunque también tenga venta o cuota.
  - Las columnas de Caja llevan signo, con los retiros en negativo.
  - En los totales, esas columnas suman a ingresos si el neto del día es positivo y a egresos si es negativo.
  - Las transferencias entre cajas de la misma moneda se netean.
- **Cuotas:** una cuota con una partida de cobro que la apunta no se suma aparte: manda la partida.
- **Gastos:** el módulo Gastos no pasa por Caja. Aparece como fila informativa, "Gastos registrados (no pasan por Caja)", sin sumar en ningún saldo.
- **Mínimos de caja:** se guardan en una tabla de configuración por sucursal. Vacío significa que no hay mínimo y solo se avisa SIN CAJA.
- **Anular una partida conciliada:** pide además el permiso `conciliar`, porque la desvincula de Caja.
- **Candidatos para conciliar:**
  - misma moneda;
  - mismo tipo (ingreso con ingreso, egreso con retiro);
  - mismo importe;
  - hasta 7 días antes o después;
  - sin conciliar;
  - sin transferencias entre cajas.
- **"Próximos 7 días":** va de hoy a hoy + 6.
- **El "equivalente en la planilla" de cada fórmula:**
  - Indica hoja y columna cuando la planilla tiene un equivalente directo.
  - Las reglas nuevas lo dicen explícitamente ("Sin equivalente en la planilla"). Son el corte real/previsto, los vencidos, la conciliación, el cambio de moneda, los otros movimientos de Caja y los gastos registrados.
- **Defecto H-1 de la planilla:**
  - Flujo diario!Q lee 'Gastos operativos'!D (Importe USD) en vez de H (Total ARS).
  - Con la fórmula correcta, el saldo final en pesos pasa de +216.161,52 a −122.751,08.
  - El sistema suma cada moneda por separado. Hay un test de regresión que lo cubre.

## Puntos abiertos

- **Gastos:** falta decidir cómo se integran al flujo, ya sea con un movimiento de Caja o como partida, sin cargarlos dos veces. Hasta entonces quedan como fila informativa.
- **Importador de la planilla (Fase 2):** carga de los datos reales de San Francisco desde "SPORTLINK | Flujo de Fondos".
- **Comisión de un cobro (Ventas confirmadas!H):** el sistema no la calcula en esta fase y no tiene fórmula en el catálogo.
- **Links del detalle de una celda:** van a Ventas o Cuotas en general, no a la venta o cuota puntual. Esas pantallas no tienen una ruta de detalle y en esta fase no se crean.
