<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import Dialog from 'primevue/dialog'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { CHIPS_RECONTACTO, fechaCorta, telefonoParaCopiar, textoAtraso, type ChipRecontacto, type Recontacto } from '@/seguimientoPresupuestos'
import { confirmarCompra, copiar } from './seguimientoApi'
import RegistrarContactoDialog from './RegistrarContactoDialog.vue'

const usd = (v: number) => new Intl.NumberFormat('es-AR', { style: 'currency', currency: 'USD' }).format(v)

const props = defineProps<{ visible: boolean }>()
const emit = defineEmits<{ close: []; historial: [id: string] }>()

type Conteos = { todos: number; siete: number; veinte: number; reprogramados: number }
const items = ref<Recontacto[]>([])
const conteos = ref<Conteos>({ todos: 0, siete: 0, veinte: 0, reprogramados: 0 })
const diasParaAtrasado = ref(3)
const chip = ref<ChipRecontacto>('todos')
const buscar = ref('')
const cargando = ref(false)
const error = ref('')
const registrar = ref<{ id: string; numero: number; cliente: string } | null>(null)
const confirmando = ref<string | null>(null)

async function cargar() {
  cargando.value = true; error.value = ''
  try {
    const r = (await http.get('/presupuestos/seguimiento/recontactos', {
      params: { motivo: chip.value === 'todos' ? undefined : chip.value, buscar: buscar.value.trim() || undefined },
    })).data
    items.value = r.items; conteos.value = r.conteos; diasParaAtrasado.value = r.diasParaAtrasado
  } catch (e) { error.value = apiErrorMessage(e, 'No se pudieron cargar los recontactos.') }
  finally { cargando.value = false }
}

let timer: ReturnType<typeof setTimeout> | undefined
watch(buscar, () => { clearTimeout(timer); timer = setTimeout(cargar, 300) })
watch(chip, cargar)
watch(() => props.visible, v => { if (v) cargar() }, { immediate: true })

const vacio = computed(() => buscar.value.trim() || chip.value !== 'todos'
  ? 'No hay recontactos que coincidan con el filtro.'
  : 'No hay presupuestos para recontactar hoy. ¡Todo al día!')

async function confirmar(x: Recontacto) {
  if (!x.ventaSugerida || confirmando.value) return
  if (!await confirmAction({ title: 'Confirmar compra',
    message: `¿${x.presupuesto.cliente} compró por el presupuesto #${String(x.presupuesto.numero).padStart(5, '0')}? Se registra "${x.ventaSugerida.nota}".`,
    confirmText: 'Confirmar compra' })) return
  confirmando.value = x.presupuesto.id
  try { await confirmarCompra(x.presupuesto.id); notify('Compra confirmada.', 'success'); await cargar() }
  catch (e) { notify(apiErrorMessage(e, 'No se pudo confirmar la compra.')) }
  finally { confirmando.value = null }
}

async function registrado() { registrar.value = null; await cargar() }
</script>

<template>
  <Dialog :visible="visible" modal header="Recontactos de presupuestos" :style="{ width: '64rem', maxWidth: '97vw' }"
    @update:visible="v => !v && emit('close')">
    <p class="m-0 mb-3 text-color-secondary">
      Presupuestos para volver a contactar a los 7 y 20 días, o en la fecha que se reprogramó. Se marcan como atrasados con más de {{ diasParaAtrasado }} días.
    </p>
    <div class="flex flex-wrap align-items-center justify-content-between gap-2 mb-3">
      <div class="flex flex-wrap gap-2" role="group" aria-label="Filtrar por motivo">
        <AppButton v-for="c in CHIPS_RECONTACTO" :key="c.value" size="small" rounded :outlined="chip !== c.value"
          :severity="chip === c.value ? undefined : 'secondary'" :label="`${c.label} (${conteos[c.conteo]})`"
          :aria-pressed="chip === c.value" @click="chip = c.value" />
      </div>
      <span class="p-input-icon-left recontactos-buscar">
        <InputText v-model="buscar" placeholder="Buscar cliente o N.º" aria-label="Buscar cliente o número de presupuesto" class="w-full" />
      </span>
    </div>

    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
    <p v-else-if="cargando && !items.length" class="text-color-secondary">Cargando…</p>
    <p v-else-if="!items.length" class="text-center py-4 text-color-secondary">{{ vacio }}</p>
    <ul v-else class="recontactos-lista">
      <li v-for="x in items" :key="x.presupuesto.id" class="recontacto" :class="{ atrasado: x.atrasado }">
        <div class="recontacto-principal">
          <div class="flex align-items-center gap-2 flex-wrap">
            <b>{{ x.presupuesto.cliente }}</b>
            <Tag :value="x.motivoTexto" :severity="x.motivo === 'reprogramado' ? 'info' : 'warn'" />
            <Tag v-if="x.atrasado" severity="danger" :value="textoAtraso(x.atraso)" />
            <small v-else class="text-color-secondary">{{ textoAtraso(x.atraso) }}</small>
          </div>
          <p class="m-0 text-sm text-color-secondary">
            #{{ String(x.presupuesto.numero).padStart(5, '0') }} · {{ fechaCorta(x.presupuesto.fecha) }} ·
            Contado {{ usd(x.presupuesto.totalContado) }} · Financiado {{ usd(x.presupuesto.totalFinanciado) }}
          </p>
          <p v-if="x.ultimoContacto" class="m-0 text-sm">
            Último contacto: <b>{{ x.ultimoContacto.estado }}</b> ({{ fechaCorta(x.ultimoContacto.fecha) }})<span v-if="x.ultimoContacto.nota"> · {{ x.ultimoContacto.nota }}</span>
          </p>
          <p v-else class="m-0 text-sm text-color-secondary">Sin contactos registrados</p>
          <div class="flex flex-wrap gap-2 mt-1">
            <AppButton v-if="x.presupuesto.telefono" size="small" text severity="secondary" icon="pi pi-copy" :label="x.presupuesto.telefono"
              tooltip="Copiar teléfono" @click="copiar(telefonoParaCopiar(x.presupuesto.telefono), 'Teléfono')" />
            <AppButton v-if="x.presupuesto.correo" size="small" text severity="secondary" icon="pi pi-copy" :label="x.presupuesto.correo"
              tooltip="Copiar email" @click="copiar(x.presupuesto.correo!, 'Email')" />
          </div>
          <div v-if="x.ventaSugerida" class="recontacto-venta">
            <span>Tiene una venta del {{ fechaCorta(x.ventaSugerida.fecha) }}. ¿Compró?</span>
            <AppButton size="small" label="Confirmar compra" icon="pi pi-check" severity="success"
              :loading="confirmando === x.presupuesto.id" @click="confirmar(x)" />
          </div>
        </div>
        <div class="recontacto-acciones">
          <AppButton size="small" label="Registrar contacto" icon="pi pi-plus"
            @click="registrar = { id: x.presupuesto.id, numero: x.presupuesto.numero, cliente: x.presupuesto.cliente }" />
          <AppButton size="small" text severity="secondary" label="Historial" @click="emit('historial', x.presupuesto.id)" />
        </div>
      </li>
    </ul>
  </Dialog>
  <RegistrarContactoDialog :presupuesto="registrar" @close="registrar = null" @saved="registrado" />
</template>

<style scoped>
.recontactos-buscar { min-width: 16rem; flex: 0 1 20rem; }
.recontactos-lista { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 0.5rem; }
.recontacto {
  display: flex; justify-content: space-between; gap: 1rem; flex-wrap: wrap;
  padding: 0.75rem 1rem; border: 1px solid var(--p-surface-200, #e4e4e7); border-radius: 0.5rem;
}
.recontacto.atrasado { border-left: 4px solid var(--p-red-500, #ef4444); }
.recontacto-principal { display: flex; flex-direction: column; gap: 0.25rem; min-width: 0; flex: 1 1 24rem; }
.recontacto-principal p { overflow-wrap: anywhere; }
.recontacto-acciones { display: flex; flex-direction: column; gap: 0.25rem; align-items: flex-end; justify-content: center; }
.recontacto-venta {
  display: flex; align-items: center; gap: 0.75rem; flex-wrap: wrap; margin-top: 0.25rem;
  padding: 0.4rem 0.6rem; border-radius: 0.4rem; background: var(--p-green-50, #f0fdf4);
}
@media (max-width: 640px) { .recontacto-acciones { align-items: stretch; width: 100%; } }
</style>
