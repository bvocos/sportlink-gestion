-- Diagnóstico de permisos por usuario (mejora del módulo de permisos).
-- SOLO LECTURA (SELECT). No modifica datos. Cubre todas las sucursales.
--
-- Uso recomendado:
--   1) Hacer backup de la base de producción.
--   2) Ejecutar este script ANTES de promover a main y guardar el resultado.
--   3) Después del deploy, volver a ejecutarlo: los usuarios en formato legacy (array) deben haber pasado a
--      formato por módulo y deben aparecer las acciones nuevas (ventas.entregar, ventas.cancelar,
--      caja.transferir, administracion.eliminar, importaciones.*, pedidos.*) copiadas de la acción de la que heredan.
--
-- Los administradores no usan PermisosJson (tienen todo); se listan igual para tener el panorama completo.

-- 1) Usuarios con rol, sucursal, estado y formato de permisos.
SELECT u."NombreUsuario"                               AS usuario,
       u."Nombre"                                      AS nombre,
       u."Rol"                                         AS rol,
       s."Nombre"                                      AS sucursal,
       u."Activo"                                      AS activo,
       CASE
         WHEN u."PermisosJson" IS NULL OR btrim(u."PermisosJson") = '' THEN 'vacío'
         WHEN left(btrim(u."PermisosJson"), 1) = '[' THEN 'legacy (array)'
         WHEN left(btrim(u."PermisosJson"), 1) = '{' THEN 'por módulo'
         ELSE 'formato desconocido'
       END                                             AS formato_permisos,
       u."PermisosJson"                                AS permisos_json,
       u."UpdatedAt"                                   AS actualizado
FROM "Usuarios" u
LEFT JOIN "Sucursales" s ON s."Id" = u."SucursalId"
ORDER BY s."Nombre" NULLS FIRST, u."Rol", u."NombreUsuario";

-- 2) Usuarios no administradores que siguen en formato legacy (array). Tras el deploy debería dar 0 filas.
SELECT u."NombreUsuario" AS usuario, s."Nombre" AS sucursal, u."PermisosJson" AS permisos_json
FROM "Usuarios" u
LEFT JOIN "Sucursales" s ON s."Id" = u."SucursalId"
WHERE u."Rol" <> 'Administrador'
  AND left(btrim(coalesce(u."PermisosJson", '')), 1) = '['
ORDER BY s."Nombre", u."NombreUsuario";

-- 3) Detalle por módulo y acción (solo usuarios no administradores con formato por módulo).
--    Las acciones que no aparecen para un usuario se consideran deshabilitadas.
--    "Ver importes" se guarda como clave plana (ej. "ventas.verMontos": true) y se muestra como acción verMontos.
SELECT u."NombreUsuario"                                                  AS usuario,
       s."Nombre"                                                         AS sucursal,
       CASE WHEN jsonb_typeof(m.value) = 'object' THEN m.key
            ELSE split_part(m.key, '.', 1) END                            AS modulo,
       CASE WHEN jsonb_typeof(m.value) = 'object' THEN a.key
            ELSE split_part(m.key, '.', 2) END                            AS accion,
       CASE WHEN jsonb_typeof(m.value) = 'object' THEN a.value
            ELSE m.value END                                              AS habilitado
FROM "Usuarios" u
LEFT JOIN "Sucursales" s ON s."Id" = u."SucursalId"
CROSS JOIN LATERAL jsonb_each(
  CASE WHEN left(btrim(coalesce(u."PermisosJson", '')), 1) = '{' THEN u."PermisosJson"::text::jsonb
       ELSE '{}'::jsonb END) m
CROSS JOIN LATERAL jsonb_each(
  CASE WHEN jsonb_typeof(m.value) = 'object' THEN m.value
       ELSE jsonb_build_object('_', m.value) END) a
WHERE u."Rol" <> 'Administrador'
ORDER BY s."Nombre", u."NombreUsuario", 3, 4;

-- 4) Banderas de sucursal que deciden qué módulos se muestran en la pantalla de permisos.
SELECT s."Nombre" AS sucursal, s."UsaImportaciones" AS usa_importaciones, s."UsaPedidos" AS usa_pedidos,
       s."UsaCuentasCaja" AS usa_cuentas_caja
FROM "Sucursales" s
ORDER BY s."Nombre";
