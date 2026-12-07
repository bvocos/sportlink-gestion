<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AppButton from '@/shared/components/AppButton.vue'
import Dialog from 'primevue/dialog'
import InputNumber from 'primevue/inputnumber'
import Message from 'primevue/message'
import Select from 'primevue/select'
import Textarea from 'primevue/textarea'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { notify } from '@/shared/uiFeedback'
import {
  calcularDiferencias, cuerpoRecepcion, formatM2, hayCantidadRecibida, precargarRecepcion, resumenDiferencias, tieneMasDeDosDecimales,
  tipoDiferencia, type LineaRecepcion, type StockDeposito,
} from '@/pedidos'

type Linea = LineaRecepcion & { agregada: boolean }

const route = useRoute(), router = useRouter()
const id = route.params.id as string
const pedido = ref<any | null>(null)
const depositos = ref<StockDeposito[]>([])
const depositoId = ref(''), observaciones = ref('')
const lineas = ref<Linea[]>([])
const loading = ref(true), saving = ref(false), error = ref(''), attempted = ref(false), confirmVisible = ref(false)
let nextKey = 1000

const deposito = computed(() => depositos.value.find(x => x.id === depositoId.value))
const productosDeposito = computed(() => (deposito.value?.productos ?? []).filter(x => !x.controlPorLotes))
const producto = (linea: Linea) => productosDeposito.value.find(x => x.tipoCespedId === linea.tipoCespedId)
const diferencias = computed(() => calcularDiferencias(lineas.value))
const resumen = computed(() => resumenDiferencias(diferencias.value))
const totalRecibido = computed(() => lineas.value.reduce((sum, l) => sum + (Number(l.recibidoM2) || 0), 0))
const totalPedido = computed(() => lineas.value.reduce((sum, l) => sum + (Number(l.pedidoM2) || 0), 0))

function erroresLinea(linea: Linea) {
  const errores: string[] = []
  if (!linea.tipoCespedId) { errores.push('Elegí un producto.'); return errores }
  const p = producto(linea)
  if (!p) errores.push(`${linea.producto || 'Este producto'} no está disponible en el depósito elegido.`)
  else if (p.colores.length && !linea.color) errores.push('Elegí el color.')
  if (linea.recibidoM2 == null || linea.recibidoM2 < 0) errores.push('Ingresá los m² recibidos (0 si no llegó).')
  else if (tieneMasDeDosDecimales(linea.recibidoM2)) errores.push('Los m² admiten hasta 2 decimales.')
  return errores
}
const hayErrores = computed(() => !depositoId.value || lineas.value.some(l => (l.recibidoM2 > 0 || l.agregada) && erroresLinea(l).length > 0) ||
  !hayCantidadRecibida(lineas.value))

/** Diferencia de la propia fila: cada línea del pedido se controla por separado aunque se repita la variante. */
function diferenciaLinea(linea: Linea) {
  const recibido = Number(linea.recibidoM2) || 0
  return { diferenciaM2: recibido - linea.pedidoM2, tipo: tipoDiferencia(linea.pedidoM2, recibido) }
}
function agregar() { lineas.value.push({ key: nextKey++, lineaId: null, tipoCespedId: '', producto: '', color: null, pedidoM2: 0, recibidoM2: 0, nota: null, agregada: true }) }
function productoCambiado(linea: Linea) {
  const p = producto(linea); linea.producto = p?.nombre ?? ''
  linea.color = p?.colores.length === 1 ? p.colores[0]! : null
}

async function load() {
  loading.value = true; attempted.value = false
  try {
    const [detalle, stock] = await Promise.all([http.get(`/pedidos/${id}`), http.get('/stock')])
    pedido.value = detalle.data
    if (pedido.value.estado === 'Recibido' || pedido.value.estado === 'Cancelado') {
      notify(`El pedido N° ${pedido.value.numero} ya fue ${pedido.value.estado === 'Recibido' ? 'recibido' : 'cancelado'}.`)
      await router.replace({ path: '/pedidos', query: { detalle: id } }); return
    }
    depositos.value = (stock.data as StockDeposito[]).filter(x => x.permiteRegistrarIngreso)
    depositoId.value = depositos.value[0]?.id ?? ''
    lineas.value = precargarRecepcion(pedido.value.lineas).map(l => ({ ...l, agregada: false }))
  } catch (e) { error.value = apiErrorMessage(e, 'No se pudo preparar la recepción.') }
  finally { loading.value = false }
}

function guardar() {
  attempted.value = true
  if (saving.value || hayErrores.value) return
  if (resumen.value.length) confirmVisible.value = true
  else void enviar()
}

async function enviar() {
  if (saving.value) return
  saving.value = true; error.value = ''
  try {
    const { data } = await http.post(`/pedidos/${id}/recepcion`, {
      depositoId: depositoId.value, observaciones: observaciones.value.trim() || null, lineas: cuerpoRecepcion(lineas.value),
    })
    confirmVisible.value = false
    notify(`Pedido N° ${data.numero} recibido. Stock ingresado correctamente.`, 'success')
    await router.push({ path: '/pedidos', query: { detalle: id } })
  } catch (e: any) {
    confirmVisible.value = false
    if (e?.response?.status === 409) {
      const mensaje = apiErrorMessage(e, 'El pedido ya no se puede recibir.')
      notify(mensaje)
      // El pedido se editó mientras tanto: se vuelve a cargar la recepción con las líneas actuales.
      if (mensaje.startsWith('El pedido cambió')) { await load(); return }
      await router.push('/pedidos'); return
    }
    error.value = apiErrorMessage(e, 'No se pudo registrar la recepción.')
  } finally { saving.value = false }
}

onMounted(load)
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center gap-2">
      <div>
        <h2 class="m-0">Recibiendo pedido N° {{ pedido?.numero ?? '' }}</h2>
        <p class="page-desc">Controlá lo que llegó: corregí las cantidades, quitá lo que no vino o agregá lo que no estaba pedido.</p>
      </div>
      <AppButton label="Volver" severity="secondary" @click="router.push({ path: '/pedidos', query: { detalle: id } })" />
    </div>
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
    <Message v-if="loading" severity="info" :closable="false">Preparando recepción…</Message>
    <form v-else-if="pedido" class="imp-form" @submit.prevent="guardar">
      <div class="imp-header-card">
        <div class="ped-header-grid">
          <div class="field">
            <label for="rec-deposito">Depósito donde ingresa</label>
            <Select input-id="rec-deposito" v-model="depositoId" :options="depositos" option-label="nombre" option-value="id" placeholder="Elegí el depósito" />
            <small v-if="!depositos.length" class="text-red-600">No hay depósitos con control de stock donde registrar el ingreso.</small>
          </div>
          <div class="field"><label>Proveedor</label><span class="block ped-readonly">{{ pedido.proveedor }}</span></div>
        </div>
        <div class="field imp-observations"><label for="rec-obs">Observaciones del ingreso</label><Textarea id="rec-obs" v-model="observaciones" maxlength="450" rows="2" auto-resize /></div>
      </div>

      <div v-for="(linea, index) in lineas" :key="linea.key" class="imp-product-card">
        <div class="imp-card-title">
          <strong v-if="linea.agregada">No estaba pedido</strong>
          <strong v-else>{{ linea.producto }}{{ linea.color ? ` · ${linea.color}` : '' }}<span v-if="linea.nota" class="ped-nota-chip">{{ linea.nota }}</span></strong>
          <AppButton text severity="danger" label="Quitar" size="small" @click="lineas.splice(index, 1)" />
        </div>
        <div class="ped-rec-grid">
          <template v-if="linea.agregada">
            <div class="field">
              <label :for="`rec-prod-${linea.key}`">Producto</label>
              <Select :input-id="`rec-prod-${linea.key}`" v-model="linea.tipoCespedId" :options="productosDeposito" option-label="nombre" option-value="tipoCespedId" filter
                placeholder="Elegí un producto" @change="productoCambiado(linea)" />
            </div>
            <div class="field">
              <label :for="`rec-color-${linea.key}`">Color</label>
              <Select v-if="producto(linea)?.colores.length" :input-id="`rec-color-${linea.key}`" v-model="linea.color" :options="producto(linea)?.colores" placeholder="Elegí el color" />
              <span v-else class="block ped-readonly">Sin variantes</span>
            </div>
          </template>
          <div v-else class="field"><label>Pedido</label><span class="block ped-readonly">{{ formatM2(linea.pedidoM2) }}</span></div>
          <div class="field">
            <label :for="`rec-m2-${linea.key}`">Recibido</label>
            <InputNumber :input-id="`rec-m2-${linea.key}`" v-model="linea.recibidoM2" :min="0" :max-fraction-digits="2" suffix=" m²" />
          </div>
          <div v-if="linea.tipoCespedId" class="field">
            <label>Diferencia</label>
            <span :class="['block ped-readonly ped-diff-badge', `ped-diff-${diferenciaLinea(linea).tipo}`]">
              {{ diferenciaLinea(linea).tipo === 'igual' ? 'Igual a lo pedido' : diferenciaLinea(linea).tipo === 'faltante'
                ? `Faltan ${formatM2(-diferenciaLinea(linea).diferenciaM2)}` : `Sobran ${formatM2(diferenciaLinea(linea).diferenciaM2)}` }}
            </span>
          </div>
        </div>
        <template v-if="attempted || linea.agregada || linea.recibidoM2 > 0">
          <small v-for="mensaje in erroresLinea(linea)" :key="mensaje" class="text-red-600 block">{{ mensaje }}</small>
        </template>
      </div>
      <div>
        <AppButton type="button" label="Agregar producto no pedido" icon="pi pi-plus" severity="secondary" :disabled="lineas.length >= 200" @click="agregar" />
      </div>
      <Message v-if="attempted && !hayCantidadRecibida(lineas)" severity="error" :closable="false">Ingresá al menos una cantidad recibida.</Message>

      <div class="imp-sticky-footer">
        <strong>Recibido: {{ formatM2(totalRecibido) }} <span class="text-color-secondary font-normal">de {{ formatM2(totalPedido) }} pedidos</span></strong>
        <div class="imp-footer-actions">
          <AppButton type="button" label="Cancelar" severity="secondary" @click="router.push({ path: '/pedidos', query: { detalle: id } })" />
          <AppButton type="submit" label="Confirmar recepción" icon="pi pi-check" :loading="saving" :disabled="saving" />
        </div>
      </div>
    </form>

    <Dialog v-model:visible="confirmVisible" modal header="Hay diferencias con lo pedido" :style="{ width: '34rem', maxWidth: '95vw' }">
      <ul class="ped-resumen">
        <li v-for="item in resumen" :key="item" :class="item.startsWith('Faltan') ? 'ped-diff-faltante' : 'ped-diff-sobrante'">{{ item }}</li>
      </ul>
      <p class="mb-0">Se ingresa al stock lo recibido y las diferencias quedan registradas en el pedido.</p>
      <template #footer>
        <AppButton label="Volver" severity="secondary" @click="confirmVisible = false" />
        <AppButton label="Confirmar recepción" :loading="saving" @click="enviar" />
      </template>
    </Dialog>
  </section>
</template>
