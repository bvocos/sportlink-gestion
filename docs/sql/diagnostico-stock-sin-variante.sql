-- Solo diagnóstico. No modifica datos.
-- Saldo histórico sin variante para productos que tienen colores configurados.
SELECT
    s."Nombre" AS "Sucursal",
    d."Nombre" AS "Deposito",
    p."Nombre" AS "Producto",
    SUM(CASE WHEN m."Tipo" IN ('SalidaPorVenta', 'AjusteSalida')
             THEN -m."CantidadM2" ELSE m."CantidadM2" END) AS "SaldoSinVarianteM2"
FROM "MovimientosStock" m
JOIN "Depositos" d ON d."Id" = m."DepositoId"
LEFT JOIN "Sucursales" s ON s."Id" = d."SucursalId"
JOIN "TiposCesped" p ON p."Id" = m."TipoCespedId"
WHERE m."Color" IS NULL
  AND p."ColoresJson" IS NOT NULL
  AND p."ColoresJson" <> '[]'
GROUP BY s."Nombre", d."Nombre", p."Nombre"
HAVING SUM(CASE WHEN m."Tipo" IN ('SalidaPorVenta', 'AjusteSalida')
                THEN -m."CantidadM2" ELSE m."CantidadM2" END) <> 0
ORDER BY s."Nombre", d."Nombre", p."Nombre";
