<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import AppButton from '@/shared/components/AppButton.vue'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Password from 'primevue/password'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import ToggleSwitch from 'primevue/toggleswitch'
import AppIcon from '@/shared/components/AppIcon.vue'
import { faPen, faTrash } from '@/shared/icons'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { auth } from '@/auth'
import { TABLE_ROWS, TABLE_ROWS_OPTIONS } from '@/shared/tablePagination'
import {
  aPayload, accesoModulo, accionVisible, aplicarPerfil, cambiarAccion, cambiarModulo, clave, copiarDeUsuario,
  desdeGuardado, marcarTodo, moduloVisible, resumenAccesos, textoModulos,
  type CatalogoPermisos, type FlagsSucursal, type ModuloCatalogo, type PerfilCatalogo, type ValoresPermisos,
} from '@/permisosUsuarios'

const roles = ['Usuario', 'Administrador']
const catalogo = ref<CatalogoPermisos | null>(null)
const catalogoError = ref('')
const nuevas = ref<string[]>([])
const avisos = ref<string[]>([])
const copiarDesde = ref<string | null>(null)

const items = ref<any[]>([])
const sucursales = ref<any[]>([])
const showForm = ref(false)
const editing = ref<string | null>(null)
const changingPassword = ref(false)
const saving = ref(false)
const error = ref('')
const loading = ref(false)
const loadError = ref('')

const blank = () => ({
  nombre: '',
  nombreUsuario: '',
  password: '',
  repetirPassword: '',
  rol: 'Usuario',
  permisos: (catalogo.value ? desdeGuardado(catalogo.value, { dashboard: { ver: true } }).valores : {}) as ValoresPermisos,
  activo: true,
  sucursalId: null as string | null,
})

const form = ref(blank())
// Editar el propio usuario: la contraseña nueva queda definitiva. Para otros usuarios es provisional.
const editingSelf = computed(() => !!editing.value && editing.value === auth.state.user?.id)
const sucursalesActivas = computed(() => sucursales.value.filter(x => x.activo))

const flagsDe = (sucursalId: string | null | undefined): FlagsSucursal => {
  const sucursal = sucursales.value.find(x => x.id === sucursalId)
  return sucursal
    ? { usaImportaciones: sucursal.usaImportaciones === true, usaPedidos: sucursal.usaPedidos === true, usaCuentasCaja: sucursal.usaCuentasCaja === true,
        usaSeguimientoPresupuestos: sucursal.usaSeguimientoPresupuestos === true, usaContabilidad: sucursal.usaContabilidad === true }
    : null
}
const flags = computed(() => flagsDe(form.value.sucursalId))
const sucursalElegida = computed(() => sucursales.value.find(x => x.id === form.value.sucursalId) ?? null)

const gruposVisibles = computed(() => {
  const cat = catalogo.value
  if (!cat) return []
  return cat.grupos
    .map(grupo => ({
      grupo,
      modulos: cat.modulos.filter(m => m.grupo === grupo && moduloVisible(m, flags.value)).sort((a, b) => a.orden - b.orden),
    }))
    .filter(x => x.modulos.length)
})

const accionesVisibles = (modulo: ModuloCatalogo) => modulo.acciones.filter(a => accionVisible(modulo, a, flags.value))
const accionesExtra = (modulo: ModuloCatalogo) => accionesVisibles(modulo).filter(a => a.clave !== 'ver')
const descripcionAcceso = (modulo: ModuloCatalogo) => modulo.acciones.find(a => a.clave === 'ver')?.descripcion ?? modulo.descripcion
const activasDe = (modulo: ModuloCatalogo) => accionesVisibles(modulo).filter(a => form.value.permisos[clave(modulo.clave, a.clave)]).length
const esNueva = (modulo: string, accion: string) => nuevas.value.includes(clave(modulo, accion))
const nuevasEnModulo = (modulo: ModuloCatalogo) => accionesVisibles(modulo).some(a => esNueva(modulo.clave, a.clave))
const nuevasVisibles = computed(() =>
  catalogo.value ? catalogo.value.modulos.flatMap(m => accionesVisibles(m).filter(a => esNueva(m.clave, a.clave))).length : 0)

const otrosUsuarios = computed(() => items.value.filter(x => x.rol !== 'Administrador' && x.id !== editing.value))

function revisado(...claves: string[]) {
  nuevas.value = nuevas.value.filter(x => !claves.includes(x))
}

function setAccion(modulo: string, accion: string, activo: boolean) {
  if (!catalogo.value) return
  const resultado = cambiarAccion(catalogo.value, form.value.permisos, clave(modulo, accion), activo, flags.value)
  form.value.permisos = resultado.valores
  avisos.value = resultado.avisos
  revisado(clave(modulo, accion))
}

function setModulo(modulo: ModuloCatalogo, activo: boolean) {
  if (!catalogo.value) return
  const resultado = cambiarModulo(catalogo.value, form.value.permisos, modulo.clave, activo, flags.value)
  form.value.permisos = resultado.valores
  avisos.value = resultado.avisos
  revisado(clave(modulo.clave, 'ver'))
}

function todoModulo(modulo: ModuloCatalogo, activo: boolean) {
  if (!catalogo.value) return
  if (!activo) return setModulo(modulo, false)
  form.value.permisos = marcarTodo(catalogo.value, form.value.permisos, true, flags.value, modulo.clave)
  avisos.value = []
  revisado(...accionesVisibles(modulo).map(a => clave(modulo.clave, a.clave)))
}

async function usarPerfil(perfil: PerfilCatalogo) {
  if (!catalogo.value) return
  const ok = await confirmAction({
    title: `Perfil ${perfil.nombre}`,
    message: `${perfil.descripcion} Se reemplazan los permisos marcados ahora; después podés ajustarlos.`,
    confirmText: 'Aplicar perfil',
  })
  if (!ok) return
  form.value.permisos = aplicarPerfil(catalogo.value, form.value.permisos, perfil, flags.value)
  avisos.value = []
  nuevas.value = []
}

async function copiarPermisos() {
  const otro = items.value.find(x => x.id === copiarDesde.value)
  if (!catalogo.value || !otro) return
  const ok = await confirmAction({
    title: 'Copiar permisos',
    message: `Se reemplazan los permisos marcados ahora por los de ${otro.nombre} (${otro.nombreUsuario}).`,
    confirmText: 'Copiar',
  })
  if (!ok) return
  form.value.permisos = copiarDeUsuario(catalogo.value, form.value.permisos, otro.permisos, flags.value)
  avisos.value = []
  nuevas.value = []
  copiarDesde.value = null
}

function resumenFila(usuario: any) {
  if (!catalogo.value) return null
  return resumenAccesos(catalogo.value, usuario.permisos, flagsDe(usuario.sucursalId))
}

async function loadCatalogo() {
  catalogoError.value = ''
  try {
    catalogo.value = (await http.get('/permisos/catalogo')).data
  } catch (e) {
    catalogoError.value = apiErrorMessage(e, 'No se pudo cargar el catálogo de permisos.')
  }
}

async function loadSucursales() {
  try {
    sucursales.value = (await http.get('/sucursales')).data
  } catch {
    sucursales.value = []
  }
}

async function load() {
  loading.value = true
  loadError.value = ''
  try {
    items.value = (await http.get('/usuarios')).data
  } catch (e) {
    loadError.value = apiErrorMessage(e, 'No se pudieron cargar los usuarios.')
  } finally {
    loading.value = false
  }
}

function cancelForm() {
  showForm.value = false
  editing.value = null
  changingPassword.value = false
  form.value = blank()
  error.value = ''
}

function resetPermisosUi() {
  nuevas.value = []
  avisos.value = []
  copiarDesde.value = null
}

function create() {
  editing.value = null
  changingPassword.value = false
  form.value = blank()
  resetPermisosUi()
  error.value = ''
  showForm.value = true
}

function edit(x: any) {
  editing.value = x.id
  changingPassword.value = false
  form.value = {
    nombre: x.nombre,
    nombreUsuario: x.nombreUsuario,
    password: '',
    repetirPassword: '',
    rol: x.rol,
    permisos: catalogo.value ? desdeGuardado(catalogo.value, x.permisos).valores : {},
    activo: x.activo,
    sucursalId: x.sucursalId || null,
  }
  resetPermisosUi()
  nuevas.value = catalogo.value && x.rol !== 'Administrador' ? desdeGuardado(catalogo.value, x.permisos).nuevas : []
  error.value = ''
  showForm.value = true
}

function togglePasswordChange() {
  changingPassword.value = !changingPassword.value
  if (!changingPassword.value) {
    form.value.password = ''
    form.value.repetirPassword = ''
  }
}

async function save() {
  if (form.value.password !== form.value.repetirPassword) {
    error.value = 'Las contraseñas no coinciden.'
    return
  }
  if (form.value.rol !== 'Administrador' && !form.value.sucursalId) {
    error.value = 'Seleccioná una sucursal.'
    return
  }
  if (!catalogo.value) {
    error.value = 'No se pudo cargar el catálogo de permisos. Recargá la página e intentá de nuevo.'
    return
  }

  saving.value = true
  error.value = ''
  try {
    const { repetirPassword: _, permisos, ...datos } = form.value
    const payload: Record<string, unknown> = { ...datos, permisos: aPayload(catalogo.value, permisos) }
    if (payload.rol === 'Administrador') payload.sucursalId = null
    if (!payload.password || (editing.value && !changingPassword.value))
      delete payload.password
    if (editing.value) await http.put(`/usuarios/${editing.value}`, payload)
    else await http.post('/usuarios', payload)
    cancelForm()
    await load()
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudo guardar el usuario.')
  } finally {
    saving.value = false
  }
}

async function remove(x: any) {
  if (!await confirmAction({ title: 'Eliminar usuario', message: `¿Querés eliminar el usuario ${x.nombreUsuario}?`, confirmText: 'Eliminar', danger: true })) return
  try { await http.delete(`/usuarios/${x.id}`); await load() }
  catch (e: any) { notify(apiErrorMessage(e, 'No se pudo eliminar el usuario.')) }
}

watch(() => form.value.rol, rol => {
  if (rol === 'Administrador') form.value.sucursalId = null
})

onMounted(async () => {
  await Promise.all([load(), loadSucursales(), loadCatalogo()])
})
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">
        {{ showForm
          ? (editing ? 'Editar usuario' : 'Nuevo usuario')
          : 'Personas habilitadas y módulos disponibles.' }}
      </p>
      <AppButton
        v-if="showForm"
        label="Volver al listado"
        icon="pi pi-arrow-left"
        severity="secondary"
        size="small"
        @click="cancelForm"
      />
      <AppButton
        v-else
        label="Nuevo usuario"
        icon="pi pi-plus"
        size="small"
        @click="create"
      />
    </div>

    <Message v-if="loadError && !showForm" severity="error" class="mb-3" :closable="false">
      {{ loadError }}
      <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="load" />
    </Message>

    <div v-else-if="!showForm" class="table-panel">
      <DataTable
        :value="items"
        :loading="loading"
        paginator
        :rows="TABLE_ROWS"
        :rows-per-page-options="TABLE_ROWS_OPTIONS"
        striped-rows
      >
        <template #empty>
          <div class="text-center py-5 text-color-secondary">No hay usuarios registrados.</div>
        </template>
        <Column header="Nombre">
          <template #body="{ data }"><b>{{ data.nombre }}</b></template>
        </Column>
        <Column field="nombreUsuario" header="Usuario" />
        <Column field="rol" header="Rol" />
        <Column header="Sucursal">
          <template #body="{ data }">{{ data.sucursalNombre || sucursales.find(x => x.id === data.sucursalId)?.nombre || '—' }}</template>
        </Column>
        <Column header="Accesos">
          <template #body="{ data }">
            <span v-if="data.rol === 'Administrador'">Todo (administrador)</span>
            <div v-else-if="resumenFila(data)" class="perm-resumen">
              <span :title="resumenFila(data)!.modulos.join(', ')">{{ textoModulos(resumenFila(data)!.modulos) }}</span>
              <small v-if="resumenFila(data)!.sensibles" class="perm-resumen-sensibles">
                {{ resumenFila(data)!.sensibles }} {{ resumenFila(data)!.sensibles === 1 ? 'acción sensible' : 'acciones sensibles' }}
              </small>
              <Tag v-if="resumenFila(data)!.nuevasSinRevisar" severity="warn" class="perm-resumen-tag"
                :value="`${resumenFila(data)!.nuevasSinRevisar} ${resumenFila(data)!.nuevasSinRevisar === 1 ? 'permiso nuevo' : 'permisos nuevos'} sin revisar`" />
            </div>
            <span v-else class="text-color-secondary">—</span>
          </template>
        </Column>
        <Column header="Estado">
          <template #body="{ data }">
            <Tag :value="data.activo ? 'Activo' : 'Inactivo'" :severity="data.activo ? 'success' : 'warn'" />
          </template>
        </Column>
        <Column header="" body-class="cell-actions">
          <template #body="{ data }">
            <div class="flex gap-1">
              <AppButton text rounded severity="secondary" aria-label="Editar usuario" @click="edit(data)">
                <AppIcon :icon="faPen" />
              </AppButton>
              <AppButton text rounded severity="danger" aria-label="Eliminar usuario" @click="remove(data)">
                <AppIcon :icon="faTrash" />
              </AppButton>
            </div>
          </template>
        </Column>
      </DataTable>
    </div>

    <article v-else class="card inline-form-panel inline-form-panel-wide">
      <form @submit.prevent="save">
        <Message v-if="error" severity="error" class="inline-form-error" :closable="false">{{ error }}</Message>

        <section class="inline-form-block">
          <header class="inline-form-block-head">
            <span>1. Datos del usuario</span>
          </header>
          <div class="grid formgrid p-fluid inline-form-grid">
            <div class="field col-12 md:col-4">
              <label for="nombre">Nombre</label>
              <InputText id="nombre" v-model="form.nombre" size="small" required />
            </div>
            <div class="field col-12 md:col-4">
              <label>Rol</label>
              <Select v-model="form.rol" :options="roles" size="small" />
            </div>
            <div v-if="form.rol !== 'Administrador'" class="field col-12 md:col-4">
              <label>Sucursal</label>
              <Select
                v-model="form.sucursalId"
                :options="sucursalesActivas"
                option-label="nombre"
                option-value="id"
                placeholder="Seleccionar sucursal"
                size="small"
                required
              />
            </div>
            <div class="field col-12 md:col-4">
              <label for="nombreUsuario">Usuario</label>
              <InputText id="nombreUsuario" v-model="form.nombreUsuario" size="small" required />
            </div>
            <div v-if="!editing || changingPassword" class="field col-12 md:col-4">
              <label for="password">Contraseña</label>
              <Password
                id="password"
                v-model="form.password"
                :feedback="false"
                toggle-mask
                autocomplete="new-password"
                required
                size="small"
                input-class="w-full"
              />
            </div>
            <div v-if="!editing || changingPassword" class="field col-12 md:col-4">
              <label for="repetirPassword">Repetir contraseña</label>
              <Password
                id="repetirPassword"
                v-model="form.repetirPassword"
                :feedback="false"
                toggle-mask
                autocomplete="new-password"
                required
                size="small"
                input-class="w-full"
              />
            </div>
            <div v-if="editing" class="field col-12 md:col-4 flex align-items-end">
              <AppButton
                type="button"
                :label="changingPassword ? 'Mantener contraseña actual' : 'Cambiar contraseña'"
                severity="secondary"
                size="small"
                @click="togglePasswordChange"
              />
            </div>
            <div v-if="!editing || changingPassword" class="field col-12">
              <small class="password-hint">
                {{ editingSelf
                  ? 'Es tu propio usuario: la nueva contraseña queda activa y no se te pedirá cambiarla.'
                  : 'Es una contraseña provisional: el usuario deberá elegir una propia la próxima vez que ingrese.' }}
              </small>
            </div>
          </div>
        </section>

        <section class="inline-form-block">
          <header class="inline-form-block-head">
            <span>2. Permisos</span>
          </header>
          <Message v-if="form.rol === 'Administrador'" severity="info" :closable="false">
            El administrador tiene acceso a todo: no hace falta elegir permisos.
          </Message>
          <Message v-else-if="catalogoError" severity="error" :closable="false">
            {{ catalogoError }}
            <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="loadCatalogo" />
          </Message>
          <Message v-else-if="!catalogo" severity="info" :closable="false">Cargando permisos…</Message>
          <div v-else class="perm-panel">
            <p class="perm-ayuda">
              <i class="pi pi-info-circle" aria-hidden="true" />
              Los cambios se aplican en segundos; el usuario no necesita volver a ingresar.
            </p>
            <p v-if="!sucursalElegida" class="perm-ayuda">
              Elegí la sucursal para ver solo los módulos que usa. Mientras tanto se muestran todos.
            </p>
            <p v-else class="perm-ayuda">
              Se muestran los módulos que usa {{ sucursalElegida.nombre }}. Los permisos de módulos que la sucursal no usa se conservan sin cambios.
            </p>

            <div class="perm-toolbar">
              <div class="perm-perfiles" role="group" aria-label="Perfiles rápidos">
                <span class="perm-toolbar-label">Perfiles rápidos:</span>
                <AppButton v-for="perfil in catalogo.perfiles" :key="perfil.clave" type="button" :label="perfil.nombre"
                  :tooltip="perfil.descripcion" size="small" severity="secondary" outlined @click="usarPerfil(perfil)" />
              </div>
              <div v-if="otrosUsuarios.length" class="perm-copiar">
                <label for="copiarDesde" class="perm-toolbar-label">Copiar permisos de otro usuario:</label>
                <Select v-model="copiarDesde" input-id="copiarDesde" :options="otrosUsuarios" option-value="id" filter
                  :option-label="(u: any) => `${u.nombre} (${u.nombreUsuario})`" placeholder="Elegir usuario" size="small" class="perm-copiar-select" />
                <AppButton type="button" label="Copiar" size="small" severity="secondary" :disabled="!copiarDesde" @click="copiarPermisos" />
              </div>
            </div>

            <Message v-if="nuevasVisibles" severity="warn" :closable="false">
              Hay {{ nuevasVisibles }} {{ nuevasVisibles === 1 ? 'permiso nuevo' : 'permisos nuevos' }} sin revisar (marcados como "Nuevo"). Empiezan deshabilitados.
            </Message>
            <Message v-for="aviso in avisos" :key="aviso" severity="info" :closable="false" class="perm-aviso">{{ aviso }}</Message>

            <section v-for="grupo in gruposVisibles" :key="grupo.grupo" class="perm-grupo" :aria-labelledby="`grupo-${grupo.grupo}`">
              <h3 :id="`grupo-${grupo.grupo}`" class="perm-grupo-titulo">{{ grupo.grupo }}</h3>
              <div class="perm-grid">
                <article v-for="modulo in grupo.modulos" :key="modulo.clave"
                  :class="['perm-card', { 'perm-card-off': !accesoModulo(form.permisos, modulo.clave), 'perm-card-nueva': nuevasEnModulo(modulo) }]">
                  <header class="perm-card-head">
                    <div class="perm-card-title">
                      <h4>{{ modulo.etiqueta }}</h4>
                      <span v-if="accionesExtra(modulo).length" class="perm-card-count">{{ activasDe(modulo) }}/{{ accionesVisibles(modulo).length }}</span>
                    </div>
                    <p>{{ modulo.descripcion }}</p>
                  </header>
                  <div class="perm-row perm-row-acceso">
                    <ToggleSwitch :input-id="`perm-${modulo.clave}-ver`" :model-value="accesoModulo(form.permisos, modulo.clave)"
                      @update:model-value="setModulo(modulo, $event)" />
                    <label :for="`perm-${modulo.clave}-ver`" class="perm-row-text">
                      <span class="perm-row-label">
                        Acceso al módulo
                        <span v-if="esNueva(modulo.clave, 'ver')" class="perm-badge perm-badge-nuevo">Nuevo</span>
                      </span>
                      <small>{{ descripcionAcceso(modulo) }}</small>
                    </label>
                  </div>
                  <ul v-if="accionesExtra(modulo).length" class="perm-acciones">
                    <li v-for="accion in accionesExtra(modulo)" :key="accion.clave" class="perm-row">
                      <ToggleSwitch :input-id="`perm-${modulo.clave}-${accion.clave}`"
                        :model-value="form.permisos[clave(modulo.clave, accion.clave)] === true"
                        :disabled="!accesoModulo(form.permisos, modulo.clave)"
                        @update:model-value="setAccion(modulo.clave, accion.clave, $event)" />
                      <label :for="`perm-${modulo.clave}-${accion.clave}`" class="perm-row-text">
                        <span class="perm-row-label">
                          {{ accion.etiqueta }}
                          <span v-if="accion.sensible" class="perm-badge perm-badge-sensible" title="Acción sensible: revisá a quién se la das">
                            <i class="pi pi-exclamation-triangle" aria-hidden="true" /> Sensible
                          </span>
                          <span v-if="esNueva(modulo.clave, accion.clave)" class="perm-badge perm-badge-nuevo">Nuevo</span>
                        </span>
                        <small>{{ accion.descripcion }}</small>
                      </label>
                    </li>
                  </ul>
                  <footer v-if="accionesExtra(modulo).length" class="perm-card-foot">
                    <AppButton type="button" text size="small" label="Marcar todo" :aria-label="`Marcar todo en ${modulo.etiqueta}`" @click="todoModulo(modulo, true)" />
                    <AppButton type="button" text size="small" severity="secondary" label="Quitar todo" :aria-label="`Quitar todo en ${modulo.etiqueta}`" @click="todoModulo(modulo, false)" />
                  </footer>
                </article>
              </div>
            </section>
          </div>
        </section>

        <div class="inline-form-footer">
          <div class="flex align-items-center gap-2">
            <ToggleSwitch v-model="form.activo" input-id="usuarioActivo" />
            <label for="usuarioActivo">Activo</label>
          </div>
          <div class="flex gap-2">
            <AppButton type="button" label="Cancelar" severity="secondary" size="small" @click="cancelForm" />
            <AppButton type="submit" :label="saving ? 'Guardando…' : 'Guardar'" :loading="saving" size="small" />
          </div>
        </div>
      </form>
    </article>
  </section>
</template>

<style scoped>
.password-hint {
  color: #5c6f65;
  font-size: 12px;
}

.perm-resumen {
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 2px;
}
.perm-resumen-sensibles {
  color: #8a5a00;
  font-size: 11px;
}
.perm-resumen-tag {
  font-size: 11px;
}

.perm-panel {
  display: flex;
  flex-direction: column;
  gap: 0.6rem;
}
.perm-ayuda {
  margin: 0;
  color: #5c6f65;
  font-size: 0.82rem;
  display: flex;
  gap: 0.4rem;
  align-items: baseline;
}
.perm-toolbar {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  gap: 0.6rem 1.2rem;
  padding: 0.6rem 0.75rem;
  border: 1px solid #e8eee6;
  border-radius: 10px;
  background: #fafcf9;
}
.perm-perfiles,
.perm-copiar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.4rem;
}
.perm-toolbar-label {
  font-size: 0.8rem;
  font-weight: 700;
  color: #12372a;
}
.perm-copiar-select {
  min-width: 14rem;
}
.perm-aviso {
  margin: 0;
}
.perm-grupo-titulo {
  margin: 0.4rem 0 0.5rem;
  font: 700 0.78rem Manrope, sans-serif;
  text-transform: uppercase;
  letter-spacing: 0.04em;
  color: #12372a;
}
.perm-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(290px, 1fr));
  gap: 0.75rem;
}
.perm-card {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  padding: 0.75rem 0.85rem;
  border: 1px solid #dfe8dd;
  border-radius: 12px;
  background: #fff;
}
.perm-card-off {
  background: #fafbfa;
}
.perm-card-nueva {
  border-color: #e0b44a;
}
.perm-card-head {
  display: block;
}
.perm-card-head h4 {
  margin: 0;
  font-size: 0.95rem;
  color: #12372a;
}
.perm-card-head p {
  margin: 0.15rem 0 0;
  font-size: 0.78rem;
  color: #5c6f65;
}
.perm-card-title {
  display: flex;
  justify-content: space-between;
  align-items: center;
  gap: 0.5rem;
}
.perm-card-count {
  font-size: 0.75rem;
  color: #5c6f65;
  font-variant-numeric: tabular-nums;
}
.perm-acciones {
  list-style: none;
  margin: 0;
  padding: 0.5rem 0 0;
  border-top: 1px dashed #e2e9e0;
  display: flex;
  flex-direction: column;
  gap: 0.55rem;
}
.perm-row {
  display: flex;
  align-items: flex-start;
  gap: 0.6rem;
}
.perm-row :deep(.p-toggleswitch) {
  flex: 0 0 auto;
  margin-top: 1px;
}
.perm-row-acceso .perm-row-label {
  font-weight: 700;
}
.perm-row-text {
  display: flex;
  flex-direction: column;
  gap: 1px;
  cursor: pointer;
  min-width: 0;
}
.perm-row-label {
  font-size: 0.85rem;
  color: #1c2b24;
  display: inline-flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.3rem;
}
.perm-row-text small {
  font-size: 0.75rem;
  color: #66776e;
  line-height: 1.3;
}
.perm-badge {
  display: inline-flex;
  align-items: center;
  gap: 0.2rem;
  border-radius: 999px;
  padding: 0 0.45rem;
  font-size: 0.68rem;
  font-weight: 700;
  line-height: 1.5;
}
.perm-badge .pi {
  font-size: 0.65rem;
}
.perm-badge-sensible {
  background: #fff1d6;
  color: #8a5a00;
}
.perm-badge-nuevo {
  background: #e3f1ff;
  color: #13528a;
}
.perm-card-foot {
  display: flex;
  gap: 0.25rem;
  margin-top: auto;
  padding-top: 0.25rem;
}

@media (max-width: 575px) {
  .perm-grid {
    grid-template-columns: 1fr;
  }
  .perm-copiar,
  .perm-copiar-select {
    width: 100%;
  }
}
</style>
