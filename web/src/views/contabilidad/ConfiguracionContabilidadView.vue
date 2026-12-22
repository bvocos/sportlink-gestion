<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import InputNumber from 'primevue/inputnumber'
import Message from 'primevue/message'
import AppButton from '@/shared/components/AppButton.vue'
import { auth } from '@/auth'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { migrarGastos, type ModoMigracionGastos, type ReporteMigracionGastos } from '@/contabilidad/api'
import { formatFecha, formatMoneda } from '@/contabilidad/contabilidad'

const form = ref<{ minimoCajaArs: number | null; minimoCajaUsd: number | null }>({ minimoCajaArs: null, minimoCajaUsd: null })
const loading = ref(false)
const saving = ref(false)
const error = ref('')

async function load() {
  loading.value = true
  error.value = ''
  try {
    form.value = (await http.get('/contabilidad/config')).data
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudo cargar la configuración.')
  } finally {
    loading.value = false
  }
}

async function save() {
  saving.value = true
  error.value = ''
  try {
    form.value = (await http.put('/contabilidad/config', form.value)).data
    notify('Configuración guardada.', 'success')
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudo guardar la configuración.')
  } finally {
    saving.value = false
  }
}

// ── Gastos → Partidas (Fase 3b) ──────────────────────────────────────────
// Visible solo con el interruptor del entorno (apagado por defecto) y el permiso contabilidad.configurar.
const migracionVisible = computed(() => auth.state.user?.migracionGastosHabilitada === true && auth.can('contabilidad', 'configurar'))
const migracion = ref<ReporteMigracionGastos | null>(null)
const migrando = ref<ModoMigracionGastos | null>(null)
const errorMigracion = ref('')

async function migrar(modo: ModoMigracionGastos) {
  if (modo === 'aplicar' && !await confirmAction({
    title: 'Migrar gastos a partidas',
    message: `Se crean ${migracion.value?.aMigrar.cantidad ?? 0} partidas de Gastos operativos (${formatMoneda(migracion.value?.aMigrar.total ?? 0, 'USD')}), realizadas y fuera de Caja: no cambian el flujo ni ningún saldo. Los gastos originales no se tocan. ¿Migrar?`,
    confirmText: 'Migrar',
  })) return
  if (modo === 'deshacer' && !await confirmAction({
    title: 'Deshacer la migración de gastos',
    message: 'Se borran las partidas que salieron de Gastos en esta sucursal (también las que se conciliaron o registraron en Caja después; los movimientos de Caja no se tocan). Los gastos originales siguen como están. ¿Deshacer?',
    confirmText: 'Deshacer', danger: true,
  })) return
  migrando.value = modo
  errorMigracion.value = ''
  try {
    const r = await migrarGastos(modo)
    if (modo === 'aplicar') notify(`Migración lista: ${r.creadas} partidas creadas.`, 'success')
    if (modo === 'deshacer') notify(`Se borraron ${r.eliminadas} partidas migradas.`, 'success')
    migracion.value = modo === 'analizar' ? r : await migrarGastos('analizar')
  } catch (e: any) {
    errorMigracion.value = apiErrorMessage(e, 'No se pudo completar la migración de gastos: no se escribió nada.')
  } finally {
    migrando.value = null
  }
}

onMounted(load)
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar">
      <p class="page-desc text-color-secondary m-0">Parámetros de la contabilidad de esta sucursal.</p>
    </div>

    <article class="card inline-form-panel config-contabilidad">
      <form @submit.prevent="save">
        <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>
        <h3 class="mt-0">Mínimo de caja</h3>
        <p class="text-color-secondary text-sm">
          Debajo de este saldo, el día se marca <b>MÍNIMO</b> en el flujo; debajo de cero, <b>SIN CAJA</b>.
          Cada moneda tiene su propio mínimo. Vacío: no hay mínimo (solo se avisa SIN CAJA).
        </p>
        <div class="grid formgrid p-fluid">
          <div class="field col-12 md:col-6">
            <label for="minimo-ars">Pesos</label>
            <InputNumber v-model="form.minimoCajaArs" input-id="minimo-ars" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR" prefix="$ " :disabled="loading" />
          </div>
          <div class="field col-12 md:col-6">
            <label for="minimo-usd">Dólares</label>
            <InputNumber v-model="form.minimoCajaUsd" input-id="minimo-usd" :min="0" :min-fraction-digits="2" :max-fraction-digits="2" locale="es-AR" prefix="US$ " :disabled="loading" />
          </div>
        </div>
        <div class="flex justify-content-end">
          <AppButton type="submit" :label="saving ? 'Guardando…' : 'Guardar'" :loading="saving" :disabled="loading" size="small" />
        </div>
      </form>
    </article>

    <article v-if="migracionVisible" class="card inline-form-panel config-contabilidad mt-3">
      <h3 class="mt-0">Gastos → Partidas</h3>
      <p class="text-color-secondary text-sm">
        Pasa cada gasto del módulo Gastos de esta sucursal a una partida de Gastos operativos, en dólares, realizada y <b>fuera de Caja</b> (F-19):
        no suma al flujo ni a ningún saldo. Los gastos originales no se modifican ni se borran. Se puede repetir (no duplica) y deshacer.
        Primero analizá; nada se escribe hasta que confirmes.
      </p>
      <Message v-if="errorMigracion" severity="error" class="mb-3" :closable="false">{{ errorMigracion }}</Message>
      <div v-if="migracion" class="text-sm mb-3">
        <p class="my-1">A migrar: <b>{{ migracion.aMigrar.cantidad }}</b> ({{ formatMoneda(migracion.aMigrar.total, 'USD') }}) · ya migrados:
          {{ migracion.yaMigrados.cantidad }} ({{ formatMoneda(migracion.yaMigrados.total, 'USD') }})</p>
        <p class="my-1">Con un retiro de Caja del mismo importe a ±3 días: <b>{{ migracion.posiblesCoincidencias }}</b>
          <small class="text-color-secondary">(solo una sugerencia: se pueden conciliar después, una por una)</small></p>
        <template v-if="migracion.raros.length">
          <p class="my-1">No se migran ({{ migracion.raros.length }}):</p>
          <ul class="my-1">
            <li v-for="g in migracion.raros" :key="g.gastoId">{{ formatFecha(g.fecha) }} · {{ formatMoneda(g.importe, 'USD') }} · {{ g.motivo }}</li>
          </ul>
        </template>
      </div>
      <div class="flex justify-content-end gap-2 flex-wrap">
        <AppButton label="Deshacer" size="small" severity="danger" outlined :loading="migrando === 'deshacer'" :disabled="!!migrando || !migracion?.yaMigrados.cantidad"
          @click="migrar('deshacer')" />
        <AppButton label="Analizar" size="small" severity="secondary" :loading="migrando === 'analizar'" :disabled="!!migrando" @click="migrar('analizar')" />
        <AppButton label="Migrar" size="small" :loading="migrando === 'aplicar'" :disabled="!!migrando || !migracion?.aMigrar.cantidad" @click="migrar('aplicar')" />
      </div>
    </article>
  </section>
</template>

<style scoped>
.config-contabilidad { max-width: 720px; }
</style>
