-- Diagnóstico del total de Caja en San Francisco: "Saldo (equivalente en USD)" vs. suma de las cajas.
-- SOLO LECTURA (SELECT). No modifica datos.
--
-- Cómo correrla:
--   1. Conectarse a la base de PRODUCCIÓN (Postgres en Railway) con psql, DBeaver o el panel "Data" de Railway.
--   2. Pegar y ejecutar el archivo completo. Devuelve una fila por caja de San Francisco y una fila "TOTAL".
--
-- Columnas:
--   saldo_en_su_moneda   lo que muestra cada recuadro de caja (pesos en las cajas ARS, dólares en las USD).
--   suma_monto_usd_hoy   suma firmada de Monto (USD a la cotización de cada movimiento): lo que suma hoy el total.
--   usd_costo_promedio   equivalente USD con la lógica nueva (cajas USD: igual a la suma; cajas ARS: costo promedio).
--   diferencia_usd       suma_monto_usd_hoy − usd_costo_promedio. Debería concentrarse en las cajas en pesos y,
--                        en la fila TOTAL, explicar los ~246,5 USD que sobran en el recuadro.
--
-- Cajas en pesos a costo promedio (mismo criterio que CuentasCajaService.CostoPromedioUsd):
--   movimientos en orden Fecha, CreatedAt, Id; ingreso: pesos += importe, usd += Monto;
--   retiro: sale usd * (importe / pesos) (o Monto si no hay pesos); si los pesos quedan < 0,005 el USD pasa a 0.

WITH RECURSIVE
sucursal AS (
    SELECT "Id" FROM "Sucursales" WHERE "Nombre" ILIKE '%San Francisco%'
),
movs AS (
    SELECT m."CuentaCajaId",
           m."Tipo",
           m."ImporteMonedaCobro" AS importe,
           m."Monto"              AS monto,
           row_number() OVER (PARTITION BY m."CuentaCajaId" ORDER BY m."Fecha", m."CreatedAt", m."Id") AS n
    FROM "MovimientosCaja" m
    JOIN "CuentasCaja" c ON c."Id" = m."CuentaCajaId"
    WHERE m."SucursalId" IN (SELECT "Id" FROM sucursal) AND c."Moneda" = 'ARS'
),
costo (cuenta, n, pesos, usd) AS (
    SELECT DISTINCT "CuentaCajaId", 0::bigint, 0::numeric, 0::numeric FROM movs
    UNION ALL
    SELECT r.cuenta, r.n + 1, p.pesos,
           CASE WHEN p.pesos < 0.005 THEN 0 ELSE p.usd END
    FROM costo r
    JOIN movs m ON m."CuentaCajaId" = r.cuenta AND m.n = r.n + 1
    CROSS JOIN LATERAL (
        SELECT CASE WHEN m."Tipo" = 'Ingreso' THEN r.pesos + m.importe ELSE r.pesos - m.importe END AS pesos,
               CASE WHEN m."Tipo" = 'Ingreso' THEN r.usd + m.monto
                    WHEN r.pesos > 0 THEN r.usd - r.usd * (m.importe / r.pesos)
                    ELSE r.usd - m.monto END AS usd
    ) p
),
costo_final AS (
    SELECT DISTINCT ON (cuenta) cuenta, round(usd, 2) AS usd
    FROM costo ORDER BY cuenta, n DESC
),
por_caja AS (
    SELECT c."Nombre"  AS caja,
           c."Moneda"  AS moneda,
           c."Activa"  AS activa,
           c."Orden"   AS orden,
           COALESCE(sum(CASE WHEN m."Tipo" = 'Ingreso' THEN m."ImporteMonedaCobro" ELSE -m."ImporteMonedaCobro" END), 0) AS saldo_en_su_moneda,
           COALESCE(sum(CASE WHEN m."Tipo" = 'Ingreso' THEN m."Monto" ELSE -m."Monto" END), 0)                           AS suma_monto_usd_hoy,
           CASE WHEN c."Moneda" = 'ARS' THEN COALESCE(max(f.usd), 0)
                ELSE COALESCE(sum(CASE WHEN m."Tipo" = 'Ingreso' THEN m."Monto" ELSE -m."Monto" END), 0) END              AS usd_costo_promedio
    FROM "CuentasCaja" c
    LEFT JOIN "MovimientosCaja" m ON m."CuentaCajaId" = c."Id"
    LEFT JOIN costo_final f ON f.cuenta = c."Id"
    WHERE c."SucursalId" IN (SELECT "Id" FROM sucursal)
    GROUP BY c."Id", c."Nombre", c."Moneda", c."Activa", c."Orden"
)
SELECT caja, moneda, activa, saldo_en_su_moneda, suma_monto_usd_hoy, usd_costo_promedio,
       suma_monto_usd_hoy - usd_costo_promedio AS diferencia_usd
FROM (
    SELECT *, 0 AS grupo FROM por_caja
    UNION ALL
    SELECT 'TOTAL', NULL, NULL, NULL, NULL, sum(suma_monto_usd_hoy), sum(usd_costo_promedio), 1 FROM por_caja
) t
ORDER BY grupo, orden, caja;
