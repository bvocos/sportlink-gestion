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
- **Fórmulas y enlaces:** cómo se calcula cada número, de dónde sale y a qué hoja y columna de la planilla corresponde. El catálogo completo (F-01 a F-22) está en esa pantalla y en el ⓘ de cada columna. Este documento no lo repite. El código fuente es `backend/src/Api/Features/Contabilidad/FormulasContables.cs`.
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
- **Saldo inicial:** sale de Caja (todo lo anterior al primer día del rango). No se tipea. Si el rango empieza en el futuro, es Caja de hoy más el previsto neto entre hoy y el día anterior a "desde", con la misma regla de vencidos (F-13).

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
- **Gastos:** hasta la Fase 3b el módulo Gastos aparecía como fila informativa ("Gastos registrados"). Desde la Fase 3b los gastos se migran a partidas fuera de Caja (F-19) y, con Contabilidad activa, se cargan en Partidas. Ver "Fase 3b".
- **Mínimos de caja:** se guardan en una tabla de configuración por sucursal. Vacío significa que no hay mínimo y solo se avisa SIN CAJA.
- **Anular una partida conciliada:** pide además el permiso `conciliar`, porque la desvincula de Caja.
- **Candidatos para conciliar:**
  - misma moneda;
  - mismo tipo (ingreso con ingreso, egreso con retiro);
  - mismo importe, con un centavo de tolerancia (para otro importe hace falta "Conciliar con diferencia", ver Fase 3a);
  - hasta 7 días antes o después;
  - sin conciliar;
  - las transferencias entre cajas solo con una pata de cambio de moneda, y una pata solo con una transferencia.
- **"Próximos 7 días":** va de hoy a hoy + 6.
- **El "equivalente en la planilla" de cada fórmula:**
  - Indica hoja y columna cuando la planilla tiene un equivalente directo.
  - Las reglas nuevas lo dicen explícitamente ("Sin equivalente en la planilla"). Son el corte real/previsto, los vencidos, la conciliación, el cambio de moneda, los otros movimientos de Caja y los registros fuera de Caja.
- **Defecto H-1 de la planilla:**
  - Flujo diario!Q lee 'Gastos operativos'!D (Importe USD) en vez de H (Total ARS).
  - Con la fórmula correcta, el saldo final en pesos pasa de +216.161,52 a −122.751,08.
  - El sistema suma cada moneda por separado. Hay un test de regresión que lo cubre.

## Importador de la planilla (Fase 2)

Carga las partidas de San Francisco desde la planilla "SPORTLINK | Flujo de Fondos" (.xlsx). Está en Contabilidad → Importar planilla.

### Qué hace y qué no

- Solo crea o actualiza partidas y las concilia con movimientos de Caja que ya existen.
  - `ExternalKey = planilla:{hoja}:{fila}`.
  - Se agrega `:ARS` o `:USD` cuando una fila da dos partidas.
- Nunca crea ni modifica movimientos de Caja, Ventas, Cuotas, Gastos ni cobros.
- No convierte monedas, no crea categorías ni campos.
- Lee los valores calculados de las celdas, no las fórmulas.
- Ubica las columnas por el texto del encabezado. Si un encabezado no se reconoce, esa hoja no se importa.
- No se importan Importacion, Negocio ni Feriados. "Flujo diario" solo se revisa: se buscan filas sin fórmula.
- No hay migración ni cambios de esquema.

### Endpoints (`/api/contabilidad/importador`)

- **`POST /analizar`** (multipart, campo `archivo`):
  - Es una vista previa y no guarda nada.
  - Ejecuta el mismo plan dentro de una transacción que después se descarta. Por eso el efecto que muestra sobre el flujo es el real.
  - Con `?formato=csv` devuelve el reporte en CSV: separador `;`, con BOM, y las celdas que empiezan con `=`, `+`, `-` o `@` neutralizadas.
- **`POST /importar`** (`confirmo=true`):
  - Es todo o nada y toma un lock por sucursal.
  - Devuelve el reporte y los ids creados.
- **`POST /deshacer`** (`{"confirmo":true}`): desconcilia y borra solo las partidas `planilla:*` de la sucursal.
- Las tres exigen el header `X-Requested-With`.
- Límites:

  | Límite | Máximo |
  |---|---|
  | Archivo | 10 MB |
  | Descomprimido | 150 MB |
  | Filas | 5000 |
  | Columnas | 60 |

- Cada importación y cada deshacer queda en la auditoría con usuario, fecha, archivo y resumen.

### Acceso

- **Acción `contabilidad.importar`:**
  - Es sensible y requiere el flag `usaContabilidad`.
  - No tiene `HeredaDe`, así que nadie la tiene por defecto. Hay que asignarla a mano desde Permisos.
- **Interruptor de entorno `Contabilidad__ImportadorPlanilla__Habilitado`** (por defecto `false`). Apagado:
  - Todo `/api/contabilidad/importador/*` responde 404. Lo hace un middleware que corre antes de la autenticación.
  - `/auth/me` informa `importadorPlanillaHabilitado=false` y la pantalla queda oculta.
- **Se prende solo en develop:**
  - En Railway, en el proyecto y entorno de develop, se define la variable `Contabilidad__ImportadorPlanilla__Habilitado=true` en el servicio sportlink-app. El cambio de variable redespliega el servicio.
  - En producción la variable no se define.

### Mapeo

| Hoja | Rubro |
|---|---|
| Financiamiento | Financiamiento (ingreso) |
| Ventas confirmadas, Deudores | CobroVenta |
| Ventas proyectadas | VentaProyectada (solo Pendiente) |
| Gastos importación | GastoImportacion |
| Salidas bancarias | SalidaBancaria (Banco + Concepto) |
| Gastos operativos | GastoOperativo |
| Impuestos | Impuesto (ARS directo + USD×TC) |
| Otros egresos | OtroEgreso |

**Importe y moneda:**
- El importe de cada partida es lo que la planilla suma en su propio flujo: las columnas **Total ARS** y **Total USD** de la fila, aunque estén tipeadas a mano.
- Una fila con Total ARS y Total USD da dos partidas.
- Si falta el total de una moneda que las columnas de entrada sí tienen, se usa la entrada y se informa el defecto "Falta Total ARS/USD". Por ejemplo, en Impuestos, el ARS directo de una fila liquidada en USD.
- Lo que dan las columnas de entrada es solo informativo:
  - en USD, el importe de venta o el importe USD;
  - en ARS, USD×TC más el ARS directo.
- Cuando difiere del total, la fila del reporte lo muestra. Por ejemplo: "venta USD 27.104, cobrado USD 11.512".
- Siempre se guarda la cotización.

**Estados:**

| Estado en la planilla | Qué hace el importador |
|---|---|
| Pendiente, Vencida, Vencido | Partida Pendiente |
| Cobrado, Pagado, Pagada, Liquidado | Concilia con un único movimiento de Caja que cumpla todo esto: misma moneda, tipo coherente, mismo importe, ±7 días, sin conciliar y que no sea transferencia. Si no hay ninguno o hay varios, no crea nada y lo informa. |
| Anulado, Anulada | Partida Anulada |
| Vacío o desconocido | Lo informa |

**Cobros:**
- **Venta:** se busca por el código "Venta XXXXXXXX" (los 8 primeros caracteres hex del Id). Si no hay código, por cliente + importe + fecha cercana, y solo si da una única venta.
- **Pendiente que coincide con una cuota pendiente** (±0,99 y ±3 días): no crea partida y se informa "ya cubierta por la cuota N°".
- **Pendiente sin cuota:** se crea la partida marcada para revisar.
- **Cobrado:** se concilia solo contra movimientos de esa venta.
- **Comisión:** se informa y no se guarda.

**Otras reglas:**
- Los demás rubros no se concilian contra movimientos ligados a ventas, cuotas o cobros.
- Si una venta proyectada deja de estar Pendiente y tenía una partida importada que nadie tocó, esa partida pasa a Anulada.

### Reimportar

- Una fila ya importada no se crea de nuevo.
- Si cambió en la planilla y la partida sigue Pendiente, sin conciliar y sin edición manual, se actualiza.
- Si está conciliada o se editó a mano, no se toca y se informa la diferencia (queda "protegida").
- **Cómo se detecta la edición manual sin cambiar el esquema:**
  - Cada importación guarda en su registro de auditoría (`Entidad = PlanillaFlujoFondos`, `DetalleJson.huellas`) una huella SHA-256 (16 hex) de cada partida.
  - Si la partida actual no coincide con su última huella, se considera editada.
  - Deshacer deja `huellas` vacío.

### Reporte

- **Conteos** por hoja y destino.
- **Control de totales** por hoja y moneda: total importado, total de la planilla, diferencia y, como dato informativo, lo que suman las columnas de entrada.
- **Defectos:**
  - importes tipeados a mano en columnas de fórmula que no son totales;
  - totales tipeados distintos de la entrada: "Total distinto del importe de venta (informativo)", o "del importe" en las hojas de pagos. Es informativo: se importa el total;
  - Total ARS o Total USD faltante;
  - filas del Flujo diario sin fórmula;
  - moneda o TC faltante;
  - fechas faltantes o imposibles;
  - estado raro o vacío;
  - datos sobre el encabezado o sin encabezado.
- **Listas:**
  - hechos sin movimiento de Caja;
  - ambiguos;
  - pendientes sin cuota o sin venta;
  - protegidas;
  - posibles pares de cambio de moneda;
  - comisiones;
  - partidas importadas que ya no están en la planilla.
- **Efecto en el flujo, antes y después:** saldo de hoy, saldo mínimo y su fecha, días SIN CAJA y vencidos, por moneda.

### Decisiones

- **Importe de las partidas:** el total que la planilla cuenta en su flujo (Total ARS / Total USD), aunque esté tipeado a mano (decisión de Bruno, 22/12/2026). La columna de entrada queda informativa.
- **La planilla real nunca entra al repo:** `*.xlsx` y el CSV de análisis están en `.gitignore`.
- **Librería de lectura:** ClosedXML 0.105.1 (MIT).
- **Comisión de cobro (Fase 3a):** se guarda en la partida del cobro (importe de venta y comisión, en USD). La huella solo los incluye cuando la fila tiene comisión, así las partidas importadas antes no aparecen como cambiadas.
- **Pares de cambio:** se informan y, si las dos partidas ya existen, se unen desde el reporte con un botón y confirmación. Nunca solos.

## Fase 3a: comisión, cambio de moneda y retoques

Migración aditiva `20261222150224_AddComisionYCambioMoneda`: agrega a `Partidas` las columnas nulas `ImporteVenta`, `Comision` y `GrupoCambioId`, más un índice filtrado sobre `GrupoCambioId`. Al bajarla se borran las tres columnas y el índice.

### Comisión de un cobro (F-21)

- Solo en cobros de ventas y ventas proyectadas. Son dos datos informativos en USD: **importe de venta** y **comisión**. No cambian el flujo, que sigue contando lo cobrado.
- **Regla, como en la planilla:** Ventas confirmadas!H = F − G, es decir importe de venta menos importe pagado al proveedor. Se guarda como un dato propio y no se deriva del importe de la partida.
- **Validaciones:** no negativa, no sin importe de venta, no mayor que la venta.
- **Importador:**
  - Las completa solo en las filas que tienen comisión: pagado cargado y menor que la venta.
  - Una fila liquidada en pesos deja la comisión en USD, como la planilla.
  - Al reimportar se actualizan solo en partidas pendientes sin tocar, con la misma regla de huella.
- **Pantalla:**
  - Diálogo de partida con los dos campos.
  - Columnas opcionales "Importe de venta" y "Comisión", ordenables.
  - Total de comisiones del filtro (sin anuladas).
  - En el detalle de una celda: "venta X, cobrado Y, comisión Z".
- **En develop:** las 6 filas de la planilla real con comisión (total USD 2.665) hoy no tienen partida. Cinco son hechos sin movimiento de Caja y la fila 20 no tiene estado. La comprobación con datos reales queda para la Fase 3b, cuando esas filas tengan partida.

### Cambio de moneda (F-22)

- **Rubro nuevo "Cambio de moneda":** una operación con dos patas que comparten `GrupoCambioId` y cotización.
  - Sale: egreso en la moneda que sale.
  - Entra: ingreso en la otra moneda.
- Cada pata guarda su tipo. El rubro no tiene tipo fijo.
- **Previsto:** las dos patas van a la columna "Cambio de moneda y transferencias", con signo (ingreso +, egreso −), cada una en su moneda. El real no cambia: sigue saliendo de las transferencias de Caja.
- **Diálogo "Cambio de moneda":** fecha, lo que sale y lo que entra.
  - La cotización implícita se valida con las mismas reglas que "Transferir" en Caja (`CuentasCajaService.CalcularTransferencia`).
  - Las dos patas se graban en una sola transacción.
- **Unir dos partidas existentes como cambio:**
  - dos pendientes, sin conciliar;
  - de monedas distintas y sentidos opuestos;
  - con confirmación.
  - Conservan fecha, moneda, importe y tipo. Si alguna tenía comisión, se borra. Queda en la auditoría.
- **Conciliación:**
  - Una pata solo con una pata de transferencia entre cajas (misma moneda, mismo sentido, mismo importe, ±7 días).
  - Una partida normal nunca con una transferencia.
  - Desconciliar, anular o eliminar una pata actúa solo sobre esa pata. La pantalla lo avisa.
- **Lo que no se puede:**
  - cargar una pata suelta por el alta normal;
  - mover una partida al rubro, o sacarla de él, editándola;
  - cambiar el importe o la moneda de una pata. Se anula el cambio y se carga de nuevo.
- **Importador:** los pares Financiamiento ARS + Salidas bancarias USD del reporte tienen un botón "Unir como cambio", habilitado cuando las dos partidas existen. Nunca se unen solos.

### Retoques

- **CSV de partidas:**
  - Las celdas de texto que empiezan con `=`, `+`, `-` o `@` (también tabulador o retorno) llevan un apóstrofo adelante, para que Excel no las tome como fórmula.
  - La función es la misma que usa el CSV del importador (`Shared/Common/CsvSeguro.cs`).
  - Suma las columnas "Importe de venta (USD)" y "Comisión (USD)".
- **Saldo inicial de un rango futuro:** Caja de hoy + previsto neto entre hoy y el día anterior a "desde", con la misma regla de vencidos. El saldo de un día es el mismo se mire desde hoy o desde ese rango.
- **Conciliar con diferencia:**
  - Conciliar exige importes iguales (tolerancia de un centavo).
  - Para otro importe hay un diálogo aparte con advertencia, que manda `permitirDiferencia: true`.
  - Deja en la nota "Conciliada con diferencia de X (partida A, Caja B)" y un registro de auditoría con los dos importes.

## Fase 3b: registros fuera de Caja, registrar en Caja y gastos en Partidas

Migración: `20261222160213_AddPartidaFueraDeCaja`. Agrega la columna `FueraDeCaja` (bool, `false` por defecto) a `Partidas`. Es aditiva: las partidas que ya existen quedan con `false` y nada cambia para ellas.

### Registros fuera de Caja (F-19)

- **Qué son:** una partida Realizada, con `FueraDeCaja = true` y sin movimiento de Caja. Es un hecho que ya pasó pero no pasó por Caja (un gasto del módulo Gastos, una fila de la planilla dada por hecha sin movimiento).
- **Qué no hacen:**
  - no son previstas ni vencidas;
  - no entran al flujo, ni al real ni al previsto, ni al detalle de una celda;
  - no suman a los totales de ingresos y egresos de la lista.
- **Dónde se ven:**
  - en Partidas, con la marca "Fuera de Caja", el filtro "Fuera de Caja" y una fila de totales propia por moneda ("Registros fuera de Caja");
  - en el CSV, con el estado "Realizada (fuera de Caja)" (sin columnas nuevas);
  - en el flujo, en el contador "Registros fuera de Caja: N (USD x / ARS y)" de las partidas del rango. Reemplaza a la fila "Gastos registrados".
- **F-19:** el ID se reusa para "Registro fuera de Caja" (la fórmula "Gastos registrados" ya no existe). No tiene equivalente en la planilla: allá estos hechos sumaban al saldo; acá quedan aparte y el saldo real sale de Caja.
- **Editar:** se puede cambiar todo, también el importe y la moneda, porque no hay movimiento que lo respalde. Un cambio de importe o moneda deja además el registro de auditoría "Corregir importe de un registro fuera de Caja", con antes y después.
- **Conciliar** un registro con un movimiento que ya existe le saca la marca y pasa a ser una partida conciliada común.
- **Eliminar:** como toda Realizada, no se elimina (409). Se anula.
- **Quién los crea:** solo la migración de gastos y el importador. El alta manual siempre crea partidas pendientes.

### Registrar en Caja

- `POST /api/contabilidad/partidas/{id}/registrar-caja`, con `{ cuentaCajaId, fecha, cotizacion, confirmo: true }`.
- **A qué partidas aplica:** a una pendiente o a un registro fuera de Caja.
  - No aplica (409) a una pata de cambio de moneda (esa va con "Transferir" en Caja y después se concilia), a una conciliada, a una anulada ni a una Realizada sin la marca.
  - Una partida de otra sucursal da 404.
- **Qué hace:**
  - crea un movimiento de Caja por el importe de la partida: un ingreso para una partida de ingreso y un retiro para una de egreso;
  - el concepto es "Contabilidad · {rubro}: {concepto}", así se identifica en Caja que salió de Contabilidad;
  - el movimiento no tiene venta ni cuota;
  - concilia la partida con el movimiento en la misma transacción: todo o nada.
- **Datos que pide:**
  - la caja: de la misma moneda y de la misma sucursal; sin caja elegida, la predeterminada de la moneda;
  - la fecha real: hoy por defecto, nunca futura. Un día pasado deja el movimiento al mediodía de ese día (hora argentina);
  - la cotización si la caja es en pesos (si no se manda, la de la partida).
- **Misma lógica que Caja:** el registro manual de Caja se movió a `Shared/Common/MovimientoManualService.cs` y lo usan los dos (`POST /api/caja/movimientos` y esta acción). Resuelve la caja, controla el permiso de banco, valida la cotización y, en un retiro, controla que alcance el saldo, con la sucursal bloqueada. Los tests de Caja siguen verdes sin tocarlos.
- **Permisos:**
  - `contabilidad.conciliar` y además `caja.crear`; si falta `caja.crear`, 403 con un mensaje claro;
  - una caja de banco pide además `caja.moverBanco` (la misma regla que Caja);
  - el administrador puede todo.
- **Auditoría:** "Registrar en Caja", con la partida, el movimiento, la caja, el importe y si era un registro fuera de Caja.
- **Pantalla:**
  - en Partidas, la acción "Registrar en Caja" abre un diálogo de dos pasos: datos y una confirmación que repite importe, moneda, caja y el efecto en el saldo de esa caja;
  - después de cargar un egreso nuevo con fecha de hoy o anterior, se ofrece "Registrar en Caja ahora". Si no, queda pendiente.

### Gastos → Partidas

- **Endpoint:** `POST /api/contabilidad/gastos/migrar` con `{ modo, confirmo }`.
  - `modo` es "analizar" (no escribe nada), "aplicar" o "deshacer". Los dos últimos piden `confirmo: true`.
  - Actúa sobre la sucursal activa.
- **Tres llaves, como el importador:**
  - el interruptor de entorno `Contabilidad__MigracionGastos__Habilitado`: apagado por defecto (la ruta responde 404 antes de autenticar) y prendido solo en develop;
  - el flag de la sucursal `usaContabilidad`;
  - el permiso `contabilidad.configurar`.
- **Pantalla:** el panel "Gastos → Partidas" en Configuración de Contabilidad, visible solo con el interruptor y el permiso. Tiene los botones Analizar, Migrar y Deshacer.
- **Qué partida genera cada gasto:**
  - Gastos operativos, egreso, en USD (el módulo Gastos vale todo en dólares), con el importe y la fecha del gasto;
  - Concepto = Categoría (o "Gasto" si está vacía), Detalle = Descripción, Nota = Observaciones;
  - Realizada y fuera de Caja;
  - `ExternalKey = gasto:{GastoId}`: aplicar de nuevo no duplica y reporta los "ya migrados".
- **No se migran** los gastos raros: importe ≤ 0, fecha imposible (antes de 2000 o después de 2100) o fecha futura. El análisis los lista con el motivo.
- **El análisis informa:**
  - cantidad y total a migrar, y ya migrados;
  - los raros;
  - cuántos coinciden con un retiro de Caja del mismo importe en USD (±0,01) a ±3 días, que no sea transferencia ni esté conciliado. Es solo una sugerencia: nada se concilia solo.
- **Los Gasto originales** no se modifican ni se borran nunca.
- **Deshacer** borra solo las partidas `gasto:*` de la sucursal, también las que se conciliaron o registraron en Caja después (los movimientos de Caja no se tocan). Informa cuántas estaban conciliadas.
- **Auditoría:** "Migración de gastos a partidas" y "Deshacer migración de gastos".

### Gastos con Contabilidad activa

- Con `usaContabilidad = true` en la sucursal:
  - el menú "Gastos" se oculta y `/gastos` lleva a Partidas con el filtro de Gastos operativos;
  - `POST`, `PUT` y `DELETE` de `/api/gastos` responden 409 "Los gastos ahora se cargan en Contabilidad → Partidas";
  - los `GET` siguen funcionando.
- En Partidas, "Nuevo gasto" abre el alta en Gastos operativos. El concepto se autocompleta también con las categorías usadas en Gastos.
- Con el flag apagado, Gastos funciona exactamente como antes.

### Opción del importador: registros fuera de Caja

- La casilla "Guardar los hechos sin movimiento de Caja como registros fuera de Caja", o el campo `fueraDeCaja=true` del formulario (también en la URL). Apagada por defecto.
- **Apagada:** igual que antes. Los hechos sin movimiento quedan como "Sin movimiento de Caja" y no se importan.
- **Prendida:**
  - esas filas se importan como Realizadas y fuera de Caja, con su `ExternalKey` de siempre (idempotente; el importe es el total de la planilla). El destino en el reporte es "Registro fuera de Caja";
  - una fila ya importada como pendiente que la planilla pasa a dar por hecha, sin movimiento, se convierte en registro;
  - no se crea ningún movimiento de Caja;
  - las ambiguas y las anuladas no cambian.
- **El análisis** muestra la cantidad y los totales por hoja, rubro y moneda (también en el CSV). Cambiar la casilla obliga a analizar de nuevo antes de importar.
- **Reimportar:**
  - un registro ya importado se mantiene al día con la planilla, con o sin la casilla;
  - las conciliadas y las editadas a mano no se tocan (siguen "Protegida");
  - si un hecho que no tenía movimiento después lo tiene en Caja, la próxima importación lo concilia y le saca la marca, sin duplicar.
- **Huella:** la marca entra a la huella solo cuando está puesta. Las partidas importadas antes conservan su huella y no pasan a contar como editadas a mano.

### Cómo volver atrás

- **Migración de gastos:** "Deshacer" en Configuración (o `modo: "deshacer"`). Los gastos originales nunca se tocaron. Después se apaga el interruptor `Contabilidad__MigracionGastos__Habilitado`.
- **Registros del importador:** "Deshacer importación" borra todas las partidas importadas de la planilla, registros incluidos. Sin la casilla, la próxima importación no crea registros nuevos.
- **Bloqueo de Gastos:** se apaga el flag `usaContabilidad` de la sucursal y Gastos vuelve a funcionar como siempre.
- **Registrar en Caja:** se desconcilia la partida y el movimiento se borra o corrige en Caja, como cualquier movimiento manual.
- **Columna:** la migración `20261222160213_AddPartidaFueraDeCaja` tiene su `Down`, que borra la columna.

## Puntos abiertos

- **Registros fuera de Caja y el saldo real:** los registros no suman a ningún saldo. Si la plata de esos hechos sí salió o entró, el saldo real se corrige en Caja (por ejemplo, el ajuste de apertura en pesos que carga Bruno a mano) o registrando cada partida en Caja.
- **Comisiones con datos reales:** se verifican al reimportar en develop, cuando las filas de Ventas confirmadas con comisión tengan partida. Además:
  - la fila 20 no tiene estado y se omite;
  - las filas 9 y 10 se liquidaron en pesos y su comisión queda en USD.
- **Links del detalle de una celda:** van a Ventas o Cuotas en general, no a la venta o cuota puntual. Esas pantallas no tienen una ruta de detalle y en esta fase no se crean.
