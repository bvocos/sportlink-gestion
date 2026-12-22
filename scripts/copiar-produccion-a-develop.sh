#!/usr/bin/env bash
# Copia los datos de producción a develop. Producción: solo lectura. Develop: se reemplaza el esquema public entero.
# Uso, prueba local y cómo volver atrás: docs/copiar-produccion-a-develop.md
#
#   scripts/copiar-produccion-a-develop.sh                            # solo comprueba (no escribe en ninguna base)
#   scripts/copiar-produccion-a-develop.sh --confirmo-pisar-develop   # copia
#
# Opciones:
#   --env RUTA                 archivo de credenciales (por defecto ~/.sportlink-copia.env), fuera del repo, con
#                              exactamente dos líneas: PROD_DATABASE_URL=postgresql://… y DEV_DATABASE_URL=postgresql://…
#   --confirmo-pisar-develop   hace la copia (sin esto, solo comprobaciones)
#   --copiar-claves-sesion     copia también DataProtectionKeys (por defecto se vacía en develop: develop genera
#                              las suyas y una cookie de producción no sirve en develop)
# Variables:
#   PGBIN       carpeta con pg_dump, pg_restore y psql (por defecto C:/Users/Usuario/tools/pgsql/bin)
#   BACKUP_DIR  carpeta de dumps y respaldos (por defecto ~/backups, fuera del repo)
set -euo pipefail
set +x # nunca mostrar comandos: llevan datos de conexión en el entorno

die() { echo "ERROR: $*" >&2; exit 1; }
log() { echo "==> $*"; }

# Endpoints permitidos. Solo se pueden cambiar para la prueba local, y entonces el destino tiene que ser localhost.
ORIGEN_ESPERADO="${ESPERADO_ORIGEN:-tokaido.proxy.rlwy.net:53428}"
DESTINO_ESPERADO="${ESPERADO_DESTINO:-maglev.proxy.rlwy.net:28300}"
PRUEBA_LOCAL=0
if [[ -n "${ESPERADO_ORIGEN:-}${ESPERADO_DESTINO:-}" ]]; then
  [[ "$DESTINO_ESPERADO" =~ ^(localhost|127\.0\.0\.1): && "$ORIGEN_ESPERADO" =~ ^(localhost|127\.0\.0\.1): ]] \
    || die "ESPERADO_ORIGEN / ESPERADO_DESTINO solo se aceptan apuntando a localhost (prueba local)."
  PRUEBA_LOCAL=1
fi

MODO=comprobar
VACIAR_CLAVES=1
ENV_FILE="$HOME/.sportlink-copia.env"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --confirmo-pisar-develop) MODO=copiar ;;
    --copiar-claves-sesion) VACIAR_CLAVES=0 ;;
    --env) [[ $# -ge 2 ]] || die "--env necesita una ruta"; ENV_FILE="$2"; shift ;;
    -h|--help) sed -n '2,17p' "$0"; exit 0 ;;
    *) die "Opción desconocida: $1" ;;
  esac
  shift
done

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
ruta_absoluta() { (cd "$(dirname "$1")" 2>/dev/null && echo "$(pwd)/$(basename "$1")") || echo "$1"; }
dentro_del_repo() { local p; p="$(ruta_absoluta "$1")"; [[ "$p" == "$REPO_ROOT"/* ]]; }

PGBIN="${PGBIN:-/c/Users/Usuario/tools/pgsql/bin}"
for exe in pg_dump pg_restore psql; do
  [[ -x "$PGBIN/$exe" || -x "$PGBIN/$exe.exe" ]] || die "No está $exe en PGBIN ($PGBIN)."
done
PG_DUMP="$PGBIN/pg_dump"; PG_RESTORE="$PGBIN/pg_restore"; PSQL="$PGBIN/psql"

BACKUP_DIR="${BACKUP_DIR:-$HOME/backups}"
mkdir -p "$BACKUP_DIR"
BACKUP_DIR="$(cd "$BACKUP_DIR" && pwd)"
dentro_del_repo "$BACKUP_DIR/x" && die "BACKUP_DIR tiene que estar fuera del repo (los dumps no se versionan)."

# ── Credenciales: lectura estricta, sin ejecutar el archivo ─────────────────────────────────
[[ -f "$ENV_FILE" ]] || die "No existe el archivo de credenciales $ENV_FILE."
dentro_del_repo "$ENV_FILE" && die "El archivo de credenciales tiene que estar fuera del repo."
PROD_DATABASE_URL=""; DEV_DATABASE_URL=""
RE_LINEA='^(PROD_DATABASE_URL|DEV_DATABASE_URL)=(postgres(ql)?://[^[:space:]"'"'"']+)$'
NUM=0
while IFS= read -r linea || [[ -n "$linea" ]]; do
  linea="${linea%$'\r'}"
  [[ -z "$linea" ]] && continue
  NUM=$((NUM + 1))
  [[ "$linea" =~ $RE_LINEA ]] || die "La línea $NUM de $ENV_FILE no es CLAVE=URL (sin comillas, espacios ni comentarios)."
  clave="${BASH_REMATCH[1]}"
  [[ -z "${!clave}" ]] || die "$clave aparece dos veces en $ENV_FILE."
  printf -v "$clave" '%s' "${BASH_REMATCH[2]}"
done < "$ENV_FILE"
(( NUM == 2 )) || die "$ENV_FILE tiene que tener exactamente dos líneas (tiene $NUM)."
[[ -n "$PROD_DATABASE_URL" && -n "$DEV_DATABASE_URL" ]] || die "Faltan PROD_DATABASE_URL o DEV_DATABASE_URL en $ENV_FILE."

# Partes de una URL. Las credenciales van en variables PG* del entorno, nunca en la línea de comandos.
urldecode() { local s="${1//+/ }"; printf '%b' "${s//%/\\x}"; }
partes() { # partes URL PREFIJO → PREFIJO_USER, _PASS, _HOST, _PORT, _DB, _QUERY
  local re='^postgres(ql)?://(([^:@/]*)(:([^@/]*))?@)?([^:/?]+)(:([0-9]+))?/([^?]+)(\?(.*))?$'
  [[ "$1" =~ $re ]] || die "Una de las URL no tiene el formato postgresql://usuario:clave@host:puerto/base."
  printf -v "${2}_USER" '%s' "$(urldecode "${BASH_REMATCH[3]}")"
  printf -v "${2}_PASS" '%s' "$(urldecode "${BASH_REMATCH[5]}")"
  local host="${BASH_REMATCH[6]}"
  printf -v "${2}_HOST" '%s' "${host,,}"
  printf -v "${2}_PORT" '%s' "${BASH_REMATCH[8]:-5432}"
  printf -v "${2}_DB" '%s' "$(urldecode "${BASH_REMATCH[9]}")"
  printf -v "${2}_QUERY" '%s' "${BASH_REMATCH[11]:-}"
}
partes "$PROD_DATABASE_URL" ORIGEN
partes "$DEV_DATABASE_URL" DESTINO
unset PROD_DATABASE_URL DEV_DATABASE_URL
ORIGEN_ID="$ORIGEN_HOST:$ORIGEN_PORT/$ORIGEN_DB"
DESTINO_ID="$DESTINO_HOST:$DESTINO_PORT/$DESTINO_DB"

# ── Validaciones de dirección, antes de cualquier conexión ──────────────────────────────────
[[ "$ORIGEN_ID" != "$DESTINO_ID" ]] || die "Origen y destino son la misma base ($DESTINO_ID). Abortado."
[[ "$ORIGEN_HOST:$ORIGEN_PORT" != "$DESTINO_HOST:$DESTINO_PORT" ]] || die "Origen y destino están en el mismo host y puerto. Abortado."
[[ "$ORIGEN_HOST:$ORIGEN_PORT" == "$ORIGEN_ESPERADO" ]] || die "El origen ($ORIGEN_HOST:$ORIGEN_PORT) no es producción ($ORIGEN_ESPERADO). Abortado."
[[ "$DESTINO_HOST:$DESTINO_PORT" == "$DESTINO_ESPERADO" ]] || die "El destino ($DESTINO_HOST:$DESTINO_PORT) no es develop ($DESTINO_ESPERADO). Abortado."

# ── Ejecución con el entorno de cada base, y errores sin datos de conexión ──────────────────
ERRLOG="$(mktemp)"; TMP="$(mktemp -d)"
trap 'rm -rf "$TMP" "$ERRLOG"' EXIT
tapar() { sed -E -e 's#postgres(ql)?://[^[:space:]]*#postgresql://***#g' -e 's/(user|usuario) "[^"]*"/\1 "***"/g' \
  -e "s/(user|usuario) [^ ,]+/\1 ***/g" ${ORIGEN_USER:+-e "s/${ORIGEN_USER//\//\\/}/***/g"} ${DESTINO_USER:+-e "s/${DESTINO_USER//\//\\/}/***/g"}; }
# en BASE ro|rw comando…   (BASE = ORIGEN o DESTINO; ro = transacciones de solo lectura forzadas por el servidor)
en() {
  local base="$1" modo="$2"; shift 2
  local u="${base}_USER" p="${base}_PASS" h="${base}_HOST" o="${base}_PORT" d="${base}_DB" q="${base}_QUERY"
  local ssl=""; [[ "${!q}" =~ (^|&)sslmode=([a-z-]+) ]] && ssl="${BASH_REMATCH[2]}"
  local opts=""; [[ "$modo" == ro ]] && opts="-c default_transaction_read_only=on"
  if ! PGUSER="${!u}" PGPASSWORD="${!p}" PGHOST="${!h}" PGPORT="${!o}" PGDATABASE="${!d}" PGSSLMODE="${ssl:-prefer}" \
       PGOPTIONS="$opts" PGCONNECT_TIMEOUT=15 PGAPPNAME=copiar-produccion-a-develop "$@" 2>"$ERRLOG"; then
    echo "Falló un comando contra ${base,,} (${!h}:${!o}/${!d}):" >&2
    tapar < "$ERRLOG" | tail -20 >&2
    return 1
  fi
}
consulta() { en "$1" "$2" "$PSQL" -X -A -t -q -v ON_ERROR_STOP=1 -c "$3" | tr -d '\r'; }

CONTEOS_SQL="SELECT table_name || '|' || (xpath('/row/c/text()', query_to_xml(format('SELECT count(*) AS c FROM %I.%I', table_schema, table_name), false, true, '')))[1]::text
  FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' ORDER BY table_name"
MIGRACIONES_SQL='SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1'
EXTENSIONES_SQL="SELECT string_agg(format('CREATE EXTENSION IF NOT EXISTS %I WITH SCHEMA public;', e.extname), ' ')
  FROM pg_extension e JOIN pg_namespace n ON n.oid = e.extnamespace WHERE n.nspname = 'public'"

SECONDS=0
echo "Destino = develop,    $DESTINO_ID"
echo "Origen  = producción, $ORIGEN_ID (solo lectura)"
(( PRUEBA_LOCAL == 0 )) || echo "(prueba local: endpoints esperados cambiados a localhost)"
echo "Respaldos y dumps en $BACKUP_DIR"
echo

# ── 1. Comprobaciones (solo lectura en las dos bases) ───────────────────────────────────────
CLIENTE="$("$PG_DUMP" --version | tr -d '\r')"
CLIENTE_MAYOR="$(grep -oE '[0-9]+' <<< "$CLIENTE" | head -1)"
ORIGEN_VER="$(consulta ORIGEN ro 'SHOW server_version_num')"
DESTINO_VER="$(consulta DESTINO ro 'SHOW server_version_num')"
log "PostgreSQL: producción $(consulta ORIGEN ro 'SHOW server_version'), develop $(consulta DESTINO ro 'SHOW server_version'); cliente: $CLIENTE"
(( CLIENTE_MAYOR >= ORIGEN_VER / 10000 )) || die "pg_dump $CLIENTE_MAYOR es más viejo que producción ($((ORIGEN_VER / 10000)))."
(( CLIENTE_MAYOR >= DESTINO_VER / 10000 )) || die "El cliente $CLIENTE_MAYOR es más viejo que develop ($((DESTINO_VER / 10000)))."
(( DESTINO_VER / 10000 >= ORIGEN_VER / 10000 )) || die "Develop tiene un PostgreSQL más viejo que producción."

log "Tamaño de la base: producción $(consulta ORIGEN ro 'SELECT pg_size_pretty(pg_database_size(current_database()))'), develop $(consulta DESTINO ro 'SELECT pg_size_pretty(pg_database_size(current_database()))')"
log "Datos de las tablas de producción (aprox. lo que ocupa el dump): $(consulta ORIGEN ro "SELECT pg_size_pretty(coalesce(sum(pg_relation_size(c.oid)), 0)) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'public' AND c.relkind = 'r'")"
EXTENSIONES="$(consulta ORIGEN ro "$EXTENSIONES_SQL")"
log "Extensiones en public de producción: ${EXTENSIONES:-ninguna}"

consulta ORIGEN ro "$MIGRACIONES_SQL" > "$TMP/mig-prod"
consulta DESTINO ro "$MIGRACIONES_SQL" > "$TMP/mig-dev"
log "Migraciones de EF: producción $(wc -l < "$TMP/mig-prod" | tr -d ' '), develop $(wc -l < "$TMP/mig-dev" | tr -d ' ')"
echo "    Solo en develop:    $(comm -13 "$TMP/mig-prod" "$TMP/mig-dev" | paste -sd ' ' - || true)"
echo "    Solo en producción: $(comm -23 "$TMP/mig-prod" "$TMP/mig-dev" | paste -sd ' ' - || true)"
[[ -z "$(comm -23 "$TMP/mig-prod" "$TMP/mig-dev")" ]] || die "Producción tiene migraciones que develop no tiene: desplegá develop antes de copiar."

consulta ORIGEN ro "$CONTEOS_SQL" > "$TMP/conteos-prod"
log "Filas por tabla en producción:"
while IFS='|' read -r t c; do printf '    %-36s %12s\n' "$t" "$c"; done < "$TMP/conteos-prod"

if [[ $MODO != copiar ]]; then
  echo
  log "Solo comprobación: no se escribió nada en ninguna base. Para copiar: --confirmo-pisar-develop."
  exit 0
fi

# ── 2. Dump de producción: SQL plano, solo public (lectura) ─────────────────────────────────
TS="$(date +%Y-%m-%d-%H%M)"
DUMP="$BACKUP_DIR/produccion-$TS.sql"
RESPALDO="$BACKUP_DIR/develop-antes-de-copiar-$TS.dump"
log "Dump de producción → $DUMP"
en ORIGEN ro "$PG_DUMP" --format=plain --schema=public --no-owner --no-acl --file="$DUMP"
grep -q '^COPY public\.' "$DUMP" || die "El dump de producción no tiene datos."
log "Dump listo: $(grep -c '^COPY public\.' "$DUMP") tablas con datos, $(du -h "$DUMP" | cut -f1)"

# ── 3. Respaldo de develop (-Fc), verificado, antes de tocarlo ──────────────────────────────
log "Respaldo de develop → $RESPALDO"
en DESTINO ro "$PG_DUMP" --format=custom --no-owner --no-acl --file="$RESPALDO"
N="$("$PG_RESTORE" --list "$RESPALDO" 2>/dev/null | grep -c 'TABLE DATA' || true)"
(( ${N:-0} > 0 )) || die "El respaldo de develop no se pudo verificar: no se restaura nada."
log "Respaldo verificado con pg_restore --list: $N tablas con datos, $(du -h "$RESPALDO" | cut -f1)"

# ── 4. Aplicación en develop, todo o nada ───────────────────────────────────────────────────
# Una sola transacción de psql (-1, ON_ERROR_STOP): vaciar public, recrear extensiones y aplicar el dump.
# Si algo falla, develop queda como estaba. pg_restore --clean no alcanza: develop puede tener tablas que
# producción no tiene (Partidas, SucursalesContabilidadConfig) con FK que impedirían borrar las de producción.
# El esquema y las extensiones se crean primero (los tipos como citext tienen que existir antes de las tablas);
# por eso se aplica una copia del dump sin su propio "CREATE SCHEMA public;".
PREPARAR="DROP SCHEMA public CASCADE; CREATE SCHEMA public; ${EXTENSIONES}"
APLICAR="$TMP/aplicar.sql"
sed -E '/^CREATE SCHEMA public;\r?$/d' "$DUMP" > "$APLICAR"
POSTERIOR="SELECT 1;"
[[ $VACIAR_CLAVES == 1 ]] && POSTERIOR="DO \$\$ BEGIN IF to_regclass('public.\"DataProtectionKeys\"') IS NOT NULL THEN TRUNCATE public.\"DataProtectionKeys\"; END IF; END \$\$;"
EXTRA=()
[[ $PRUEBA_LOCAL == 1 && -n "${COPIA_FALLA_PRUEBA:-}" ]] && EXTRA=(-c "SELECT 1/0 AS falla_de_prueba;")
log "Aplicando en develop ($DESTINO_ID) en una sola transacción…"
en DESTINO rw "$PSQL" -X -q -1 -v ON_ERROR_STOP=1 -c "SET client_min_messages = warning;" -c "$PREPARAR" -f "$APLICAR" -c "$POSTERIOR" "${EXTRA[@]}" >/dev/null \
  || die "La aplicación falló y se deshizo: develop quedó como estaba. Respaldo igual disponible: $RESPALDO"

# Contadores identity/serial alineados con los Id copiados (mismo SQL que IdentitySequences.AlignAsync).
ALINEAR="$(sed -n '/AlignSql = """/,/""";/p' "$REPO_ROOT/backend/src/Api/Shared/Database/IdentitySequences.cs" | sed '1d;$d')"
[[ -n "$ALINEAR" ]] || die "No se encontró el SQL de IdentitySequences."
consulta DESTINO rw "$ALINEAR" >/dev/null
log "Secuencias de identidad alineadas."

# ── 5. Conteos producción vs develop ────────────────────────────────────────────────────────
consulta DESTINO ro "$CONTEOS_SQL" > "$TMP/conteos-dev"
echo
printf '    %-36s %12s %12s\n' "Tabla" "Producción" "Develop"
DIFERENCIAS=0
while IFS='|' read -r tabla prod; do
  dev="$(grep -E "^$tabla\|" "$TMP/conteos-dev" | cut -d'|' -f2 || true)"
  marca=""
  if [[ $VACIAR_CLAVES == 1 && "$tabla" == DataProtectionKeys && "$dev" == 0 ]]; then marca="  (vaciada a propósito)"
  elif [[ "$prod" != "$dev" ]]; then marca="  DISTINTO"; DIFERENCIAS=$((DIFERENCIAS + 1)); fi
  printf '    %-36s %12s %12s%s\n' "$tabla" "$prod" "${dev:-—}" "$marca"
done < "$TMP/conteos-prod"
echo
(( DIFERENCIAS == 0 )) || die "$DIFERENCIAS tablas con conteos distintos."
log "Listo en ${SECONDS}s. Respaldo de develop para volver atrás: $RESPALDO"
log "Las migraciones que develop tiene de más se aplican al reiniciar la app de develop."
