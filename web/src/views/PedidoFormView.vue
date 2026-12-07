<script setup lang="ts">
import { computed, nextTick, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import InputNumber from 'primevue/inputnumber'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Select from 'primevue/select'
import Textarea from 'primevue/textarea'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { notify } from '@/shared/uiFeedback'
import { isoDate } from '@/shared/dateFilters'
import {
  formatM2, productosPedibles, resumenPorVariante, stockVariante, subtotalesPorProducto, tieneMasDeDosDecimales, totalM2,
  type StockDeposito,
} from '@/pedidos'

type Linea = { key: number; tipoCespedId: string; color: string | null; cantidadM2: number | null; nota: string; productoGuardado?: string }

const route = useRoute(), router = useRouter()
const id = computed(() => route.params.id as string | undefined)
const depositos = ref<StockDeposito[]>([])
const loading = ref(true), saving = ref(false), error = ref(''), attempted = ref(false), numero = ref<number | null>(null)
const backendErrors = ref<Record<string, string>>({})
const form = ref({ fecha: isoDate(), proveedor: 'Sportlink', observaciones: '', lineas: [] as Linea[] })
let nextKey = 0

const productos = computed(() => productosPedibles(depositos.value))
const producto = (linea: Linea) => productos.value.find(x => x.tipoCespedId === linea.tipoCespedId)
const nombreProducto = (linea: Linea) => producto(linea)?.nombre ?? linea.productoGuardado ?? ''
const lineasConNombre = computed(() => form.value.lineas.map(x => ({ ...x, producto: nombreProducto(x) })))
const total = computed(() => totalM2(form.value.lineas))
const subtotales = computed(() => subtotalesPorProducto(lineasConNombre.value).filter(x => x.totalM2 > 0))
// Mismo producto y color en varias líneas (una por destinatario): se muestra el total por variante.
const resumenVariantes = computed(() => {
  const resumen = resumenPorVariante(lineasConNombre.value)
  return resumen.some(x => x.lineas > 1) ? resumen.filter(x => x.totalM2 > 0) : []
})

function erroresLinea(linea: Linea, index: number) {
  const errores: string[] = []
  if (!linea.tipoCespedId) errores.push('Elegí un producto.')
  else if (!producto(linea)) errores.push('Este producto ya no está disponible para pedir.')
  const colores = producto(linea)?.colores ?? []
  if (colores.length && !linea.color) errores.push('Elegí el color.')
  if (!(Number(linea.cantidadM2) > 0)) errores.push('Ingresá los m² (mayor que cero).')
  else if (tieneMasDeDosDecimales(Number(linea.cantidadM2))) errores.push('Los m² admiten hasta 2 decimales.')
  if (linea.nota.length > 200) errores.push('La nota admite hasta 200 caracteres.')
  const backend = Object.entries(backendErrors.value).filter(([k]) => k.startsWith(`lineas[${index}]`)).map(([, v]) => v)
  return [...errores, ...backend]
}
const hayErrores = computed(() => !form.value.fecha || form.value.proveedor.length > 150 || form.value.observaciones.length > 500 ||
  form.value.lineas.length > 100 || form.value.lineas.some((l, i) => erroresLinea(l, i).length > 0))

function agregarLinea() { form.value.lineas.push({ key: nextKey++, tipoCespedId: '', color: null, cantidadM2: 0, nota: '' }) }
/** Inserta debajo otra línea con el mismo producto y color (otro destinatario), m² y nota vacíos, y pone el foco en los m². */
async function repetirLinea(index: number) {
  const origen = form.value.lineas[index]!
  const nueva: Linea = { key: nextKey++, tipoCespedId: origen.tipoCespedId, color: origen.color, cantidadM2: null, nota: '', productoGuardado: origen.productoGuardado }
  form.value.lineas.splice(index + 1, 0, nueva)
  backendErrors.value = {}
  await nextTick()
  document.getElementById(`ped-m2-${nueva.key}`)?.focus()
}
function productoCambiado(linea: Linea) { const colores = producto(linea)?.colores ?? []; linea.color = colores.length === 1 ? colores[0]! : null; backendErrors.value = {} }
function stockActual(linea: Linea) { return linea.tipoCespedId ? stockVariante(depositos.value, linea.tipoCespedId, linea.color) : null }

async function load() {
  loading.value = true
  try {
    depositos.value = (await http.get('/stock')).data
    if (id.value) {
      const { data } = await http.get(`/pedidos/${id.value}`)
      if (data.estado === 'Recibido' || data.estado === 'Cancelado') {
        notify(`El pedido N° ${data.numero} ya fue ${data.estado === 'Recibido' ? 'recibido' : 'cancelado'} y no se puede editar.`)
        await router.replace({ path: '/pedidos', query: { detalle: data.id } }); return
      }
      numero.value = data.numero
      form.value = {
        fecha: data.fecha, proveedor: data.proveedor, observaciones: data.observaciones ?? '',
        lineas: data.lineas.filter((l: any) => l.cantidadPedidaM2 > 0).map((l: any) => ({
          key: nextKey++, tipoCespedId: l.tipoCespedId, color: l.color, cantidadM2: Number(l.cantidadPedidaM2), nota: l.nota ?? '', productoGuardado: l.producto,
        })),
      }
    }
    if (!form.value.lineas.length) agregarLinea()
  } catch (e) { error.value = apiErrorMessage(e, 'No se pudo preparar el pedido.') }
  finally { loading.value = false }
}

async function save() {
  attempted.value = true
  if (saving.value || hayErrores.value) return
  saving.value = true; error.value = ''; backendErrors.value = {}
  try {
    const payload = {
      fecha: form.value.fecha, proveedor: form.value.proveedor.trim() || null, observaciones: form.value.observaciones.trim() || null,
      lineas: form.value.lineas.map(l => ({ tipoCespedId: l.tipoCespedId, color: l.color, cantidadM2: l.cantidadM2, nota: l.nota.trim() || null })),
    }
    let pedidoId = id.value
    if (pedidoId) await http.put(`/pedidos/${pedidoId}`, payload)
    else pedidoId = (await http.post('/pedidos', payload)).data.id
    notify(id.value ? `Pedido N° ${numero.value} guardado.` : 'Pedido creado.', 'success')
    await router.push({ path: '/pedidos', query: { detalle: pedidoId } })
  } catch (e: any) {
    const errors = e?.response?.data?.errors as Record<string, string[]> | undefined
    if (errors) backendErrors.value = Object.fromEntries(Object.entries(errors).map(([k, v]) => [k, Array.isArray(v) ? String(v[0]) : String(v)]))
    error.value = errors ? 'Revisá los datos marcados.' : apiErrorMessage(e, 'No se pudo guardar el pedido.')
  } finally { saving.value = false }
}

onMounted(load)
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center gap-2">
      <div>
        <h2 class="m-0">{{ id ? `Editar pedido N° ${numero ?? ''}` : 'Nuevo pedido' }}</h2>
        <p class="page-desc">Sumá los productos y colores a medida que se juntan las necesidades.</p>
      </div>
      <AppButton label="Volver" severity="secondary" @click="router.push(id ? { path: '/pedidos', query: { detalle: id } } : '/pedidos')" />
    </div>
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
    <Message v-if="loading" severity="info" :closable="false">Preparando pedido…</Message>
    <form v-else class="imp-form" @submit.prevent="save">
      <div class="imp-header-card">
        <div class="ped-header-grid">
          <div class="field"><label for="ped-fecha">Fecha</label><AppDatePicker id="ped-fecha" v-model="form.fecha" required /></div>
          <div class="field">
            <label for="ped-proveedor">Proveedor</label>
            <InputText id="ped-proveedor" v-model="form.proveedor" maxlength="150" placeholder="Sportlink" />
            <small v-if="backendErrors.proveedor" class="text-red-600">{{ backendErrors.proveedor }}</small>
          </div>
        </div>
        <div class="field imp-observations"><label for="ped-obs">Observaciones</label><Textarea id="ped-obs" v-model="form.observaciones" maxlength="500" rows="2" auto-resize /></div>
      </div>

      <Message v-if="!productos.length" severity="warn" :closable="false">No hay productos para pedir: se necesitan productos activos, sin control por lotes, en un depósito con control de stock.</Message>

      <div v-for="(linea, index) in form.lineas" :key="linea.key" class="imp-product-card">
        <div class="imp-card-title">
          <strong>Línea {{ index + 1 }}<span v-if="linea.nota.trim()" class="ped-nota-chip">{{ linea.nota.trim() }}</span></strong>
          <div class="ped-card-actions">
            <AppButton text severity="secondary" label="Repetir producto" icon="pi pi-clone" size="small" :disabled="!linea.tipoCespedId || form.lineas.length >= 100"
              @click="repetirLinea(index)" />
            <AppButton text severity="danger" label="Quitar" size="small" @click="form.lineas.splice(index, 1)" />
          </div>
        </div>
        <div class="ped-line-grid">
          <div class="field ped-line-product">
            <label :for="`ped-prod-${linea.key}`">Producto</label>
            <Select :id="`ped-prod-${linea.key}`" v-model="linea.tipoCespedId" :options="productos" option-label="nombre" option-value="tipoCespedId"
              filter placeholder="Elegí un producto" @change="productoCambiado(linea)" />
          </div>
          <div class="field">
            <label :for="`ped-color-${linea.key}`">Color</label>
            <Select v-if="producto(linea)?.colores.length" :id="`ped-color-${linea.key}`" v-model="linea.color" :options="producto(linea)?.colores" placeholder="Elegí el color" />
            <InputText v-else :id="`ped-color-${linea.key}`" model-value="Sin variantes" disabled />
          </div>
          <div class="field">
            <label :for="`ped-m2-${linea.key}`">m²</label>
            <InputNumber :input-id="`ped-m2-${linea.key}`" v-model="linea.cantidadM2" :min="0" :max-fraction-digits="2" suffix=" m²" />
          </div>
          <div class="field ped-line-note">
            <label :for="`ped-nota-${linea.key}`">Nota (para quién es)</label>
            <InputText :id="`ped-nota-${linea.key}`" v-model="linea.nota" maxlength="200" placeholder="Ej.: para Sky Curt" />
          </div>
        </div>
        <small v-if="stockActual(linea) !== null && (!producto(linea)?.colores.length || linea.color)" class="ped-stock">
          Stock actual{{ linea.color ? ` en ${linea.color}` : '' }}: <b>{{ formatM2(stockActual(linea)!) }}</b>
        </small>
        <template v-if="attempted || linea.tipoCespedId">
          <small v-for="mensaje in erroresLinea(linea, index).filter(m => attempted || !m.startsWith('Ingresá') && !m.startsWith('Elegí'))" :key="mensaje" class="text-red-600 block">{{ mensaje }}</small>
        </template>
      </div>
      <Message v-if="attempted && form.lineas.length > 100" severity="error" :closable="false">El pedido admite hasta 100 líneas.</Message>
      <div>
        <AppButton type="button" label="Agregar línea" icon="pi pi-plus" severity="secondary" :disabled="form.lineas.length >= 100" @click="agregarLinea" />
      </div>

      <div v-if="subtotales.length > 1" class="imp-header-card ped-subtotals">
        <strong>Subtotales por producto</strong>
        <div v-for="s in subtotales" :key="s.producto" class="ped-subtotal-row"><span>{{ s.producto }}</span><b>{{ formatM2(s.totalM2) }}</b></div>
      </div>
      <div v-if="resumenVariantes.length" class="imp-header-card ped-subtotals">
        <strong>Resumen por producto y color</strong>
        <div v-for="v in resumenVariantes" :key="`${v.tipoCespedId}|${v.color}`" class="ped-subtotal-row">
          <span>{{ v.producto }}{{ v.color ? ` ${v.color}` : '' }}<small v-if="v.lineas > 1" class="text-color-secondary"> · {{ v.lineas }} líneas</small></span>
          <b>{{ formatM2(v.totalM2) }}</b>
        </div>
      </div>

      <div class="imp-sticky-footer">
        <strong>Total: {{ formatM2(total) }}</strong>
        <div class="imp-footer-actions">
          <AppButton type="button" label="Cancelar" severity="secondary" @click="router.push(id ? { path: '/pedidos', query: { detalle: id } } : '/pedidos')" />
          <AppButton type="submit" label="Guardar pedido" :loading="saving" :disabled="saving" />
        </div>
      </div>
    </form>
  </section>
</template>
