<script setup lang="ts">
import { onMounted, ref } from 'vue'
import InputNumber from 'primevue/inputnumber'
import Message from 'primevue/message'
import AppButton from '@/shared/components/AppButton.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { notify } from '@/shared/uiFeedback'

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
  </section>
</template>

<style scoped>
.config-contabilidad { max-width: 720px; }
</style>
