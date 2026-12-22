# Copiar los datos de producción a develop

`scripts/copiar-produccion-a-develop.sh` reemplaza el esquema `public` de **develop** por una copia del de **producción**.

- **Dirección:** siempre producción → develop.
- **Producción:** solo se lee.
- **Develop:** se pisa entero, después de guardar un respaldo verificado.
- **Datos:** se copian tal cual, sin anonimizar. Develop es un entorno privado.

## Protecciones

- **Modo seguro por defecto:** sin `--confirmo-pisar-develop`, el script solo hace comprobaciones de lectura y no escribe en ninguna base.
- **Endpoints exactos:** el origen tiene que ser `tokaido.proxy.rlwy.net:53428` (producción) y el destino `maglev.proxy.rlwy.net:28300` (develop). Si son la misma base, o cualquier otra combinación, el script aborta antes de conectarse.
- **Producción en solo lectura:** todas las conexiones a producción usan `default_transaction_read_only=on`, así que el propio servidor rechaza cualquier escritura. Contra producción solo corren `pg_dump` y `SELECT`.
- **Credenciales:**
  - Se leen de un archivo fuera del repo, en forma estricta: exactamente dos líneas `CLAVE=URL`, sin comillas, espacios ni comentarios. El archivo no se ejecuta.
  - Pasan a los programas en variables `PG*` del entorno, nunca en la línea de comandos.
  - En pantalla solo aparece `host:puerto/base`. Los errores de `psql` y `pg_dump` se muestran con el usuario y las URL tapados.
- **Respaldo de develop antes de tocarlo:** se guarda con `pg_dump -Fc` y se verifica con `pg_restore --list`. Si no se puede verificar, no se aplica nada.
- **Todo o nada:** la aplicación en develop es una sola transacción de `psql` (`-1`, `ON_ERROR_STOP=1`). Si algo falla, develop queda como estaba.

## Qué hace

1. **Comprobaciones (solo lectura):**
   - versiones de PostgreSQL de las dos bases y de `pg_dump`; el cliente tiene que ser igual o más nuevo que los servidores;
   - tamaño de cada base y tamaño aproximado del dump;
   - extensiones del esquema public;
   - migraciones de EF de cada lado;
   - filas por tabla en producción.
2. **Dump de producción:** `pg_dump --format=plain --schema=public --no-owner --no-acl` a `~/backups/produccion-AAAA-MM-DD-HHMM.sql`.
3. **Respaldo de develop:** `~/backups/develop-antes-de-copiar-AAAA-MM-DD-HHMM.dump`, verificado.
4. **Aplicación en develop, en una transacción:**
   - `DROP SCHEMA public CASCADE`;
   - `CREATE SCHEMA public`;
   - las extensiones de producción (por ejemplo `citext`);
   - (el `CREATE SCHEMA public` propio del dump se saca, porque el esquema y las extensiones tienen que existir antes de las tablas)
   - el dump.
5. **Claves de sesión:** vacía `DataProtectionKeys` en develop, dentro de la misma transacción. Develop genera las suyas al arrancar, y una cookie de sesión de producción no sirve en develop. Las sesiones abiertas en develop se cierran. Para copiarlas también: `--copiar-claves-sesion`.
6. **Secuencias:** realinea las secuencias de identidad con el mismo SQL de `IdentitySequences.AlignAsync`.
7. **Conteos:** imprime la tabla de conteos producción vs develop. Si alguna tabla no coincide, termina con error. `DataProtectionKeys` figura como "vaciada a propósito".

### Por qué no `pg_restore --clean`

Develop puede tener tablas que producción todavía no tiene, como `Partidas` y `SucursalesContabilidadConfig` de `AddContabilidad`, con claves foráneas hacia tablas de producción. `--clean` solo borra lo que viene en el dump, así que esas claves impiden los `DROP` y la restauración entera se deshace. Vaciar el esquema dentro de la misma transacción evita el problema y sigue siendo atómico.

## Requisitos

- **Binarios portables de PostgreSQL**, de la misma versión mayor que el servidor o más nueva. Hoy las dos bases de Railway son PostgreSQL 18.
  - Fuente: el zip oficial de EnterpriseDB (`postgresql-18.x-windows-x64-binaries.zip`, de <https://www.enterprisedb.com/download-postgresql-binaries>). Verificar la suma con el `.sha256` publicado.
  - Descomprimirlo en `C:\Users\Usuario\tools`, de modo que quede `C:\Users\Usuario\tools\pgsql\bin`.
  - No hace falta tocar el PATH ni instalar servicios: el script usa `PGBIN`, que por defecto es `C:/Users/Usuario/tools/pgsql/bin`.
- **Archivo de credenciales** `C:\Users\Usuario\.sportlink-copia.env` (o la ruta que se pase con `--env`), con exactamente estas dos líneas:

  ```
  PROD_DATABASE_URL=postgresql://USUARIO:CLAVE@tokaido.proxy.rlwy.net:53428/BASE
  DEV_DATABASE_URL=postgresql://USUARIO:CLAVE@maglev.proxy.rlwy.net:28300/BASE
  ```

  Cada URL es la conexión pública (TCP proxy) del Postgres de cada proyecto en Railway: servicio **Postgres** → **Connect** → **Public Network**. **Borrar el archivo al terminar:** tiene la clave de producción.

## Uso (desde Git Bash)

```bash
# 1. Solo comprobar (no escribe en ninguna base)
scripts/copiar-produccion-a-develop.sh

# 2. Copiar (pisa develop)
scripts/copiar-produccion-a-develop.sh --confirmo-pisar-develop
```

Los dumps quedan en `~/backups`, o en `BACKUP_DIR` si se define. El script se niega a usar una carpeta dentro del repo. Los archivos `*.dump` y `*.sql` de respaldos están en `.gitignore`, y ningún dump se sube a ningún lado.

### Después de copiar

Develop queda con el esquema y los datos de producción. Las migraciones que develop tiene de más (por ejemplo `AddContabilidad`) se aplican solas al reiniciar la app de develop. Después del reinicio:

- Revisar los logs y `__EFMigrationsHistory`.
- Volver a prender en develop los flags por sucursal que se estén probando, por ejemplo `UsaContabilidad` en San Francisco. Después de la copia, cada flag vuelve a tener el valor de producción.

## Cómo volver atrás

Se restaura el respaldo de develop que se tomó justo antes de pisarlo, también en una sola transacción. En Git Bash, con las partes de la URL de develop en variables `PG*` para no ponerlas en la línea de comandos:

```bash
PGBIN=/c/Users/Usuario/tools/pgsql/bin
RESPALDO=~/backups/develop-antes-de-copiar-AAAA-MM-DD-HHMM.dump
export PGHOST=maglev.proxy.rlwy.net PGPORT=28300 PGDATABASE=BASE PGUSER=USUARIO
read -rs -p "Clave de develop: " PGPASSWORD; export PGPASSWORD; echo
"$PGBIN/pg_restore" --no-owner --no-acl -f "$TEMP/respaldo.sql" "$RESPALDO"
"$PGBIN/psql" -X -q -1 -v ON_ERROR_STOP=1 -c "DROP SCHEMA public CASCADE; CREATE SCHEMA public;" -f "$TEMP/respaldo.sql"
rm "$TEMP/respaldo.sql"; unset PGPASSWORD
```

Después, reiniciar la app de develop.

## Prueba local

`C:\Users\Usuario\tools\pg-test\probar.sh` (fuera del repo) levanta con `initdb` y `pg_ctl` dos clusters descartables, solo en localhost, en los puertos 55433 y 55434. Cada uno tiene usuario y clave, y uno hace de "producción" y el otro de "develop", con una tabla extra con claves foráneas como `Partidas`. La prueba verifica:

- la copia completa y los conteos;
- que un fallo inyectado al final de la aplicación deja develop intacta;
- que cada validación aborta: misma base, origen y destino invertidos, host equivocado, `.env` con texto de más, con comillas o con una línea faltante;
- que ninguna salida muestra la clave ni una URL con usuario.

Al terminar, detiene y borra las bases.

Para la prueba, el script acepta `ESPERADO_ORIGEN` y `ESPERADO_DESTINO` solo si los dos apuntan a localhost. Ahí también admite `COPIA_FALLA_PRUEBA=1` para inyectar el fallo.
