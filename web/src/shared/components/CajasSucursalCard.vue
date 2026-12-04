<script setup lang="ts">
// Administración → Cajas de la sucursal activa (solo si la sucursal trabaja con varias cajas).
import { computed, onMounted, ref } from 'vue'
import Checkbox from 'primevue/checkbox'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import AppIcon from '@/shared/components/AppIcon.vue'
import { faPen, faPowerOff } from '@/shared/icons'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import type { CuentaCaja } from '@/cuentasCaja'

const usaCuentasCaja = ref(false)
const cajas = ref<(CuentaCaja & { tieneMovimientos?: boolean })[]>([])
const nombre = ref('')
const moneda = ref<'USD' | 'ARS'>('USD')
const tipo = ref<'Efectivo' | 'Banco'>('Efectivo')
const editingId = ref<string | null>(null)
const error = ref('')
const saving = ref(false)
const editing = computed(() => cajas.value.find(x => x.id === editingId.value) ?? null)
// Moneda y tipo quedan fijos en las predeterminadas y en las cajas con movimientos.
const datosFijos = computed(() => !!editing.value && (editing.value.esPredeterminada || editing.value.tieneMovimientos))
const monedas = [{ label: 'Dólares (USD)', value: 'USD' }, { label: 'Pesos (ARS)', value: 'ARS' }]
const tipos = [{ label: 'Efectivo', value: 'Efectivo' }, { label: 'Banco', value: 'Banco' }]

async function load() {
  try {
    usaCuentasCaja.value = (await http.get('/caja/cuentas/disponibles')).data?.usaCuentasCaja === true
    if (usaCuentasCaja.value) cajas.value = (await http.get('/caja/cuentas')).data
  } catch (e) { error.value = apiErrorMessage(e, 'No se pudieron cargar las cajas.') }
}

function edit(caja: CuentaCaja) {
  editingId.value = caja.id; nombre.value = caja.nombre; moneda.value = caja.moneda; tipo.value = caja.tipo; error.value = ''
}
function cancel() {
  editingId.value = null; nombre.value = ''; moneda.value = 'USD'; tipo.value = 'Efectivo'; error.value = ''
}

async function save() {
  if (saving.value) return
  const valor = nombre.value.trim()
  if (!valor) { error.value = 'Ingresá el nombre de la caja.'; return }
  saving.value = true
  try {
    const body = { nombre: valor, moneda: moneda.value, tipo: tipo.value }
    if (editing.value) await http.put(`/caja/cuentas/${editing.value.id}`, datosFijos.value ? { nombre: valor } : body)
    else await http.post('/caja/cuentas', body)
    cancel(); await load()
  } catch (e) { error.value = apiErrorMessage(e, 'No se pudo guardar la caja.') }
  finally { saving.value = false }
}

async function toggle(caja: CuentaCaja) {
  if (saving.value) return
  saving.value = true; error.value = ''
  try { await http.patch(`/caja/cuentas/${caja.id}/estado`, { activa: caja.activa === false }); await load() }
  catch (e) { error.value = apiErrorMessage(e, 'No se pudo cambiar el estado de la caja.') }
  finally { saving.value = false }
}

function saldo(caja: CuentaCaja) {
  return new Intl.NumberFormat('es-AR', { style: 'currency', currency: caja.moneda, currencyDisplay: 'code' }).format(caja.saldo ?? 0)
}

onMounted(load)
</script>

<template>
  <article v-if="usaCuentasCaja" class="card mb-3">
    <div class="flex justify-content-between align-items-center flex-wrap gap-2 mb-3">
      <div>
        <h2 class="m-0 text-lg">Cajas de la sucursal</h2>
        <small class="text-color-secondary">Efectivo y bancos. Cada caja tiene una moneda fija.</small>
      </div>
      <form class="caja-form" @submit.prevent="save">
        <div class="flex gap-2 flex-wrap">
          <InputText v-model="nombre" placeholder="Nombre de la caja" maxlength="80" aria-label="Nombre de la caja" />
          <Select v-model="moneda" :options="monedas" option-label="label" option-value="value" size="small"
            :disabled="datosFijos" aria-label="Moneda" />
          <Select v-model="tipo" :options="tipos" option-label="label" option-value="value" size="small"
            :disabled="datosFijos" aria-label="Tipo" />
          <AppButton type="submit" :label="editingId ? 'Guardar caja' : 'Crear caja'" size="small" :loading="saving" />
          <AppButton v-if="editingId" type="button" label="Cancelar" severity="secondary" size="small" :disabled="saving" @click="cancel" />
        </div>
        <small v-if="datosFijos" class="text-color-secondary">
          {{ editing?.esPredeterminada ? 'Es una caja predeterminada: solo se puede renombrar.' : 'Ya tiene movimientos: solo se puede renombrar.' }}
        </small>
      </form>
    </div>
    <Message v-if="error" severity="error" :closable="false" class="mb-2">{{ error }}</Message>
    <div class="flex flex-wrap gap-2">
      <div v-for="caja in cajas" :key="caja.id" class="caja-item flex align-items-center gap-2 border-1 surface-border border-round px-3 py-2">
        <b>{{ caja.nombre }}</b>
        <Tag :value="caja.moneda" severity="secondary" />
        <Tag v-if="caja.tipo === 'Banco'" value="Banco" severity="info" />
        <Tag :value="caja.activa === false ? 'Inactiva' : 'Activa'" :severity="caja.activa === false ? 'warn' : 'success'" />
        <small class="text-color-secondary">{{ saldo(caja) }}</small>
        <AppButton text rounded severity="secondary" title="Editar caja" @click="edit(caja)"><AppIcon :icon="faPen" /></AppButton>
        <AppButton v-if="!caja.esPredeterminada" text rounded severity="secondary" :disabled="saving"
          :title="caja.activa === false ? 'Activar' : 'Desactivar'" @click="toggle(caja)"><AppIcon :icon="faPowerOff" /></AppButton>
      </div>
    </div>
  </article>
</template>

<style scoped>
.caja-form { display: grid; gap: 0.35rem; max-width: 100%; }
.caja-item { flex-wrap: wrap; max-width: 100%; }
</style>
