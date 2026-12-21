<script setup lang="ts">
import { ref, watch } from 'vue'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import Dialog from 'primevue/dialog'
import Message from 'primevue/message'
import AppButton from '@/shared/components/AppButton.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { formatFecha, formatMoneda } from './contabilidad'

const props = defineProps<{ visible: boolean; partida: any | null }>()
const emit = defineEmits<{ 'update:visible': [value: boolean]; saved: [partida: any] }>()

const candidatos = ref<any[]>([])
const loading = ref(false)
const error = ref('')
const conciliando = ref<string | null>(null)

watch(() => props.visible, async visible => {
  if (!visible || !props.partida) return
  candidatos.value = []
  error.value = ''
  loading.value = true
  try {
    candidatos.value = (await http.get(`/contabilidad/partidas/${props.partida.id}/candidatos-caja`)).data
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudieron buscar movimientos de Caja.')
  } finally {
    loading.value = false
  }
})

async function conciliar(m: any) {
  conciliando.value = m.id
  error.value = ''
  try {
    const { data } = await http.post(`/contabilidad/partidas/${props.partida.id}/conciliar`, { movimientoCajaId: m.id })
    emit('saved', data)
    emit('update:visible', false)
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudo conciliar.')
  } finally {
    conciliando.value = null
  }
}
</script>

<template>
  <Dialog :visible="visible" modal header="Conciliar con Caja" :style="{ width: 'min(820px, 96vw)' }" @update:visible="emit('update:visible', $event)">
    <template v-if="partida">
      <p class="mt-0">
        <b>{{ partida.concepto }}</b> · {{ formatFecha(partida.fecha) }} · {{ formatMoneda(partida.importe, partida.moneda) }}
      </p>
      <p class="text-color-secondary text-sm">
        Se muestran los movimientos de Caja en {{ partida.moneda === 'USD' ? 'dólares' : 'pesos' }}, del mismo tipo ({{ partida.tipo === 'Ingreso' ? 'ingreso' : 'retiro' }}),
        por el mismo importe, hasta 7 días antes o después y que no estén conciliados. Las transferencias entre cajas no se concilian.
      </p>
      <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>
      <DataTable :value="candidatos" :loading="loading" size="small" striped-rows>
        <template #empty>
          <p class="text-center text-color-secondary">No hay movimientos de Caja que coincidan. Registrá el movimiento en Caja y volvé a intentar.</p>
        </template>
        <Column header="Fecha"><template #body="{ data: m }">{{ formatFecha(m.fechaArgentina) }}</template></Column>
        <Column header="Caja"><template #body="{ data: m }">{{ m.caja }}</template></Column>
        <Column header="Concepto" body-class="cell-wrap"><template #body="{ data: m }">{{ m.concepto }}<small v-if="m.usuario" class="block text-color-secondary">{{ m.usuario }}</small></template></Column>
        <Column header="Importe" body-class="cell-num"><template #body="{ data: m }"><b>{{ formatMoneda(m.importe, m.moneda) }}</b></template></Column>
        <Column header="">
          <template #body="{ data: m }">
            <AppButton label="Conciliar" size="small" :loading="conciliando === m.id" :disabled="!!conciliando" @click="conciliar(m)" />
          </template>
        </Column>
      </DataTable>
    </template>
  </Dialog>
</template>
