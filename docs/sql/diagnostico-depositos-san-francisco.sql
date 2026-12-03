-- Diagnóstico de depósitos antes de pasar alguno a "sin control de stock".
-- SOLO LECTURA (SELECT). Ejecutar en producción y revisar antes de desmarcar "Controla stock".
-- No modifica datos. Cubre todas las sucursales; para San Francisco mirar sus filas.
--
-- Si un depósito que pasará a ficticio tiene stock real que conviene conservar, moverlo ANTES a mano:
-- ajuste de salida en el ficticio + ingreso en el depósito real (no hay transferencias automáticas).

-- 1) Depósitos: si es el propio de la sucursal, si controla stock, ventas y movimientos.
SELECT s."Nombre"                                   AS sucursal,
       d."Nombre"                                   AS deposito,
       (s."DepositoPropioId" = d."Id")              AS es_deposito_propio,
       d."ControlaStock"                            AS controla_stock,
       d."Activo"                                   AS activo,
       (SELECT count(*) FROM "Ventas" v
         WHERE v."DepositoId" = d."Id" AND v."Estado" <> 'Cancelada')         AS ventas_no_canceladas,
       (SELECT max(v."FechaVenta") FROM "Ventas" v
         WHERE v."DepositoId" = d."Id" AND v."Estado" <> 'Cancelada')         AS ultima_venta,
       (SELECT count(*) FROM "Ventas" v
         WHERE v."DepositoId" = d."Id" AND NOT v."MueveStock")                AS ventas_sin_stock,
       (SELECT count(*) FROM "MovimientosStock" m WHERE m."DepositoId" = d."Id") AS movimientos_stock
FROM "Depositos" d
LEFT JOIN "Sucursales" s ON s."Id" = d."SucursalId"
ORDER BY s."Nombre", es_deposito_propio DESC, d."Nombre";

-- 2) Saldo actual por depósito / producto / importación / color (solo saldos distintos de cero).
SELECT s."Nombre"                         AS sucursal,
       d."Nombre"                         AS deposito,
       d."ControlaStock"                  AS controla_stock,
       t."Nombre"                         AS producto,
       i."Codigo"                         AS codigo_importacion,
       m."Color"                          AS color,
       sum(CASE WHEN m."Tipo" IN ('SalidaPorVenta', 'AjusteSalida') THEN -m."CantidadM2" ELSE m."CantidadM2" END) AS saldo_m2
FROM "MovimientosStock" m
JOIN "Depositos" d          ON d."Id" = m."DepositoId"
LEFT JOIN "Sucursales" s    ON s."Id" = d."SucursalId"
JOIN "TiposCesped" t        ON t."Id" = m."TipoCespedId"
LEFT JOIN "Importaciones" i ON i."Id" = m."ImportacionId"
GROUP BY s."Nombre", d."Nombre", d."ControlaStock", t."Nombre", i."Codigo", m."Color"
HAVING sum(CASE WHEN m."Tipo" IN ('SalidaPorVenta', 'AjusteSalida') THEN -m."CantidadM2" ELSE m."CantidadM2" END) <> 0
ORDER BY s."Nombre", d."Nombre", t."Nombre", i."Codigo" NULLS FIRST, m."Color" NULLS FIRST;

-- 3) Stock "anterior sin código" de productos importados en depósitos que controlan stock:
--    con la regla nueva ese stock no se puede vender hasta asignarle un código
--    (Stock → reasignar importación).
SELECT s."Nombre" AS sucursal, d."Nombre" AS deposito, t."Nombre" AS producto, m."Color" AS color,
       sum(CASE WHEN m."Tipo" IN ('SalidaPorVenta', 'AjusteSalida') THEN -m."CantidadM2" ELSE m."CantidadM2" END) AS saldo_sin_codigo_m2
FROM "MovimientosStock" m
JOIN "Depositos" d       ON d."Id" = m."DepositoId"
LEFT JOIN "Sucursales" s ON s."Id" = d."SucursalId"
JOIN "TiposCesped" t     ON t."Id" = m."TipoCespedId"
WHERE m."ImportacionId" IS NULL AND t."EsImportado" AND NOT t."ControlPorLotes"
  AND d."ControlaStock" AND coalesce(s."UsaImportaciones", true)
GROUP BY s."Nombre", d."Nombre", t."Nombre", m."Color"
HAVING sum(CASE WHEN m."Tipo" IN ('SalidaPorVenta', 'AjusteSalida') THEN -m."CantidadM2" ELSE m."CantidadM2" END) > 0
ORDER BY s."Nombre", d."Nombre", t."Nombre";
