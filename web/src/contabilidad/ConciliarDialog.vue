<script setup lang="ts">
import { computed, ref, watch } from 'vue'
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
const esPata = computed(() => props.partida?.rubro === 'CambioMoneda')

// "Conciliar con diferencia" (F-15): diálogo aparte, con advertencia, para movimientos de otro importe.
const diferenciaVisible = ref(false)
const conDiferencia = ref<any[]>([])
const cargandoDiferencia = ref(false)
const errorDiferencia = ref('')
const elegido = ref<any | null>(null)

async function buscar(diferencia: boolean) {
  const { data } = await http.get(`/contabilidad/partidas/${props.partida.id}/candidatos-caja`, { params: diferencia ? { conDiferencia: true } : undefined })
  return data as any[]
}

watch(() => props.visible, async visible => {
  if (!visible || !props.partida) return
  candidatos.value = []
  error.value = ''
  loading.value = true
  try {
    candidatos.value = await buscar(false)
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudieron buscar movimientos de Caja.')
  } finally {
    loading.value = false
  }
})

async function enviar(m: any, permitirDiferencia: boolean) {
  conciliando.value = m.id
  try {
    const { data } = await http.post(`/contabilidad/partidas/${props.partida.id}/conciliar`, { movimientoCajaId: m.id, permitirDiferencia })
    emit('saved', data)
    diferenciaVisible.value = false
    emit('update:visible', false)
  } finally {
    conciliando.value = null
  }
}

async function conciliar(m: any) {
  error.value = ''
  try {
    await enviar(m, false)
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'No se pudo conciliar.')
  }
}

async function abrirDiferencia() {
  diferenciaVisible.value = true
  elegido.value = null
  errorDiferencia.value = ''
  conDiferencia.value = []
  cargandoDiferencia.value = true
  try {
    // Solo los de importe distinto: los iguales ya están en la lista de arriba.
    conDiferencia.value = (await buscar(true)).filter(m => Math.abs(m.diferencia) > 0.01)
  } catch (e: any) {
    errorDiferencia.value = apiErrorMessage(e, 'No se pudieron buscar movimientos de Caja.')
  } finally {
    cargandoDiferencia.value = false
  }
}

async function confirmarDiferencia() {
  if (!elegido.value) return
  errorDiferencia.value = ''
  try {
    await enviar(elegido.value, true)
  } catch (e: any) {
    errorDiferencia.value = apiErrorMessage(e, 'No se pudo conciliar.')
  }
}

const textoDiferencia = (m: any) => `${m.diferencia > 0 ? '+' : ''}${formatMoneda(m.diferencia, m.moneda)}`
</script>

<template>
  <Dialog :visible="visible" modal header="Conciliar con Caja" :style="{ width: 'min(820px, 96vw)' }" @update:visible="emit('update:visible', $event)">
    <template v-if="partida">
      <p class="mt-0">
        <b>{{ partida.concepto }}</b> · {{ formatFecha(partida.fecha) }} · {{ formatMoneda(partida.importe, partida.moneda) }}
      </p>
      <p v-if="esPata" class="text-color-secondary text-sm">
        Es una pata de un cambio de moneda: se concilia solo con la pata de una transferencia entre cajas ("Transferir" en Caja) en
        {{ partida.moneda === 'USD' ? 'dólares' : 'pesos' }}, que {{ partida.tipo === 'Ingreso' ? 'entra' : 'sale' }}, por el mismo importe, hasta 7 días antes o después.
        La otra pata se concilia aparte.
      </p>
      <p v-else class="text-color-secondary text-sm">
        Se muestran los movimientos de Caja en {{ partida.moneda === 'USD' ? 'dólares' : 'pesos' }}, del mismo tipo ({{ partida.tipo === 'Ingreso' ? 'ingreso' : 'retiro' }}),
        por el mismo importe (hasta un centavo de diferencia), hasta 7 días antes o después y que no estén conciliados. Las transferencias entre cajas
        solo se concilian con un cambio de moneda.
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
      <div class="flex justify-content-end mt-3">
        <AppButton label="Conciliar con diferencia…" size="small" severity="secondary" text :disabled="!!conciliando" @click="abrirDiferencia" />
      </div>
    </template>
  </Dialog>

  <Dialog v-model:visible="diferenciaVisible" modal header="Conciliar con diferencia" :style="{ width: 'min(760px, 96vw)' }">
    <template v-if="partida">
      <Message severity="warn" class="mb-3" :closable="false">
        El movimiento de Caja no es por el mismo importe que la partida ({{ formatMoneda(partida.importe, partida.moneda) }}). Si conciliás igual,
        el flujo toma lo que pasó por Caja, la partida queda realizada con su importe original y la diferencia queda escrita en la nota y en la auditoría.
        Usalo solo si la diferencia está explicada (comisión bancaria, redondeo, pago parcial que no se va a completar).
      </Message>
      <Message v-if="errorDiferencia" severity="error" class="mb-3" :closable="false">{{ errorDiferencia }}</Message>
      <DataTable v-model:selection="elegido" :value="conDiferencia" :loading="cargandoDiferencia" selection-mode="single" data-key="id" size="small" striped-rows>
        <template #empty>
          <p class="text-center text-color-secondary">No hay movimientos de otro importe en esa moneda, de ese tipo y en ±7 días.</p>
        </template>
        <Column selection-mode="single" header-style="width: 2.5rem" />
        <Column header="Fecha"><template #body="{ data: m }">{{ formatFecha(m.fechaArgentina) }}</template></Column>
        <Column header="Caja"><template #body="{ data: m }">{{ m.caja }}</template></Column>
        <Column header="Concepto" body-class="cell-wrap"><template #body="{ data: m }">{{ m.concepto }}</template></Column>
        <Column header="Importe" body-class="cell-num"><template #body="{ data: m }"><b>{{ formatMoneda(m.importe, m.moneda) }}</b></template></Column>
        <Column header="Diferencia" body-class="cell-num"><template #body="{ data: m }"><span class="text-orange-600">{{ textoDiferencia(m) }}</span></template></Column>
      </DataTable>
      <div class="flex justify-content-end gap-2 mt-3">
        <AppButton label="Cancelar" severity="secondary" size="small" @click="diferenciaVisible = false" />
        <AppButton :label="elegido ? `Conciliar con diferencia de ${textoDiferencia(elegido)}` : 'Elegí un movimiento'" severity="warn" size="small"
          :disabled="!elegido" :loading="!!conciliando" @click="confirmarDiferencia" />
      </div>
    </template>
  </Dialog>
</template>
