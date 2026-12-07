<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AppButton from '@/shared/components/AppButton.vue'
import AppDatePicker from '@/shared/components/AppDatePicker.vue'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import InputNumber from 'primevue/inputnumber'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Panel from 'primevue/panel'
import Select from 'primevue/select'
import Textarea from 'primevue/textarea'
import AppIcon from '@/shared/components/AppIcon.vue'
import { faCheck, faPen, faPlus, faTrash } from '@/shared/icons'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { formatCurrency as money } from '@/shared/formatters'
import ClienteAutocomplete from '@/shared/components/ClienteAutocomplete.vue'
import NuevoClienteForm from '@/shared/components/NuevoClienteForm.vue'
import { auth } from '@/auth'
import { branchContext } from '@/branchContext'
import { importeEnPesos, validarCotizacion, type MonedaCaja } from '@/monedaCaja'
import { isoDate } from '@/shared/dateFilters'
import { entregaAutomatica, equivalenteArs, saldoVenta } from '@/ventaSaldo'
import { controlaStock, depositoPorDefecto, etiquetaDeposito, productosParaDeposito, requiereCodigoImportacion } from '@/depositoStock'
import { cajaPorDefecto, opcionesCaja, useCuentasCaja } from '@/cuentasCaja'
import PagoPorCajas from '@/shared/components/PagoPorCajas.vue'
import { filasIniciales, pagosPayload, requiereCotizacionPagos, resumenPago, type FilaPago } from '@/pagoPorCajas'

const router = useRouter()
const route = useRoute()
const editingId = computed(() => typeof route.params.id === 'string' ? route.params.id : '')
const clientes = ref<any[]>([])
const maestros = ref<any>({ tiposCesped: [], alicuotasIva: [] })
const depositos = ref<any[]>([])
const saving = ref(false)
const error = ref('')
const loading = ref(false)
const loadError = ref('')
const editingLine = ref<number | null>(null)
const showNewClient = ref(false)
const showProductEntry = ref(true)
const importacionOptions = ref<Record<string, any[]>>({})
const blueVenta = ref<number | null>(null)
const entregaModificada = ref(false)
const currencyOptions = [{ label: 'Dólares', value: 'USD' }, { label: 'Pesos', value: 'ARS' }]
// Con varias cajas, la caja reemplaza a "Cobrado en" y define la moneda de la entrega.
const { usaCuentasCaja, cuentas: cuentasCaja, cargar: cargarCuentas, buscar: buscarCaja } = useCuentasCaja()
const opcionesCajaEntrega = computed(() => opcionesCaja(cuentasCaja.value))
// Entrega repartida en cajas (una fila = una caja); la última fila es el resto.
const filasEntrega = ref<FilaPago[]>([])

const estados = ['Confirmada', 'Futura', 'Entregada', 'Cancelada']
const formasPago = ['Contado', 'Transferencia', 'Cheque', 'Cuotas', 'Otros']
const usaImportaciones = computed(() => branchContext.state.active?.usaImportaciones ?? auth.state.user?.usaImportaciones ?? true)
// Al editar manda lo guardado en la venta (mueveStock); al crear, la configuración del depósito elegido.
const ventaMueveStock = ref<boolean | null>(null)
const depositoActual = computed(() => depositos.value.find(x => x.id === form.value.depositoId))
const depositoControla = computed(() => editingId.value && ventaMueveStock.value !== null
  ? ventaMueveStock.value : controlaStock(depositoActual.value))
// Código de importación y stock solo cuentan en depósitos que controlan stock.
const usaCodigo = computed(() => usaImportaciones.value && depositoControla.value)
const opcionesDeposito = computed(() => depositos.value.map(x => ({ ...x, etiqueta: etiquetaDeposito(x) })))
// Líneas de la venta original sin código: al editar se toleran (mismo producto y color).
const originalSinCodigo = ref(new Set<string>())

const line = () => ({ tipoCespedId: '', importacionId: null as string | null, color: '', cantidadM2: 1, precioCompraM2: 0, precioVentaM2: 0, total: 0 })
const draft = ref(line())
const form = ref({
  clienteId: '', fechaVenta: isoDate(), lineas: [] as ReturnType<typeof line>[],
  sucursalId: '', depositoId: '',
  montoEntrega: 0, formaPago: 'Contado', cantidadCuotas: null as number | null, estado: 'Confirmada',
  monedaEntrega: 'USD' as MonedaCaja, cotizacionEntrega: null as number | null,
  cuentaCajaEntregaId: null as string | null,
  cotizacionVenta: null as number | null,
  fechaEntregaEstimada: null as string | null, costoEnvio: 0, otrosCostos: 0, alicuotaIvaId: '', observaciones: '',
})

const totalProductos = computed(() => form.value.lineas.reduce((sum, x) => sum + Number(x.total || 0), 0))
const totalVenta = computed(() => totalProductos.value)
const entregaPesos = computed(() => importeEnPesos(form.value.montoEntrega, form.value.cotizacionEntrega))
const totalPesos = computed(() => equivalenteArs(totalVenta.value, form.value.cotizacionVenta))
const saldoPendiente = computed(() => form.value.formaPago === 'Cuotas' ? 0 : saldoVenta(totalVenta.value, form.value.montoEntrega))
const saldoPesos = computed(() => equivalenteArs(saldoPendiente.value, form.value.cotizacionVenta))
const productosDisponibles = computed(() =>
  productosParaDeposito<any>(maestros.value.tiposCesped, form.value.depositoId, depositoControla.value))

function product(row: any) { return productosDisponibles.value.find((x: any) => x.id === row.tipoCespedId) }
function disponible(row: any) {
  if (usaCodigo.value && product(row)?.esImportado) {
    return Number((importacionOptions.value[importKey(row)] ?? []).find(x => x.importacionId === row.importacionId)?.saldoM2 ?? 0)
  }
  const stockProduct = depositos.value.find(x => x.id === form.value.depositoId)?.productos
    ?.find((x: any) => x.tipoCespedId === row.tipoCespedId)
  if (!product(row)?.colores?.length) return Number(stockProduct?.stockActualM2 ?? 0)
  return Number(stockProduct?.variantes?.find((x: any) => (x.color ?? '') === (row.color ?? ''))?.saldoM2 ?? 0)
}
async function selectProduct(row: any) {
  const p = product(row)
  if (!p) return
  row.precioCompraM2 = p.costoM2
  row.precioVentaM2 = p.precioVentaM2
  row.color = p.colores?.length === 1 ? p.colores[0] : ''
  row.importacionId = null
  if (p.esImportado && usaCodigo.value) await colorChanged(row)
  recalculate(row)
}
function importKey(row: any) { return `${row.tipoCespedId}:${row.color ?? ''}` }
function toleraSinCodigo(row: any) { return originalSinCodigo.value.has(importKey(row).toLowerCase()) }
// En el depósito real el "stock anterior sin código" no se ofrece, salvo en la línea original de una venta vieja.
function opcionesImportacion(row: any) {
  return (importacionOptions.value[importKey(row)] ?? []).filter(x => x.importacionId || toleraSinCodigo(row))
}
async function loadImportOptions(tipoCespedId: string, color?: string | null) {
  const { data } = await http.get('/ventas/importaciones/saldos', { params: { depositoId: form.value.depositoId, tipoCespedId, color: color || undefined } })
  const rows = data.map((x: any) => ({ ...x, opcion: `${x.etiqueta} — ${new Intl.NumberFormat('es-AR', { maximumFractionDigits: 2 }).format(x.saldoM2)} m² disponibles` }))
  importacionOptions.value[`${tipoCespedId}:${color ?? ''}`] = rows
  return rows
}
async function colorChanged(row: any) {
  row.importacionId = null
  if (!product(row)?.esImportado || !usaCodigo.value) return
  await loadImportOptions(row.tipoCespedId, row.color)
  const opciones = opcionesImportacion(row)
  if (opciones.length) row.importacionId = opciones[0].importacionId
}
function recalculate(row: any) { row.total = Math.round(Number(row.cantidadM2 || 0) * Number(row.precioVentaM2 || 0) * 100) / 100 }
function saveLine() {
  if (!draft.value.tipoCespedId || draft.value.cantidadM2 <= 0 || draft.value.precioCompraM2 <= 0 || draft.value.precioVentaM2 <= 0 || draft.value.total <= 0) {
    error.value = 'Completá todos los datos del producto antes de agregarlo.'
    return
  }
  if (product(draft.value)?.colores?.length && !draft.value.color) {
    error.value = 'Seleccioná el color del producto.'
    return
  }
  if (requiereCodigoImportacion(depositoControla.value, usaImportaciones.value, product(draft.value)) &&
    !(toleraSinCodigo(draft.value) && !draft.value.importacionId) &&
    !opcionesImportacion(draft.value).some(x => (x.importacionId ?? null) === (draft.value.importacionId ?? null))) {
    error.value = 'Seleccioná el código de importación del producto.'
    return
  }
  if (depositoControla.value && draft.value.cantidadM2 > disponible(draft.value)) {
    error.value = `Stock insuficiente para la variante seleccionada. Disponible: ${disponible(draft.value)} m².`
    return
  }
  if (editingLine.value === null) form.value.lineas.push({ ...draft.value })
  else form.value.lineas[editingLine.value] = { ...draft.value }
  draft.value = line()
  editingLine.value = null
  showProductEntry.value = false
  error.value = ''
}
function startNewLine() { draft.value = line(); editingLine.value = null; showProductEntry.value = true; error.value = '' }
function cancelLine() { draft.value = line(); editingLine.value = null; showProductEntry.value = form.value.lineas.length === 0; error.value = '' }
function editLine(index: number) { draft.value = { ...form.value.lineas[index]! }; editingLine.value = index; showProductEntry.value = true; window.scrollTo({ top: 300, behavior: 'smooth' }) }
function removeLine(index: number) {
  form.value.lineas.splice(index, 1)
  if (editingLine.value === index) { draft.value = line(); editingLine.value = null }
  showProductEntry.value = form.value.lineas.length === 0
}
function productName(id: string) { return maestros.value.tiposCesped.find((x: any) => x.id === id)?.nombre ?? 'Producto' }
function clientCreated(cliente: any) { clientes.value.push(cliente); form.value.clienteId = cliente.id; showNewClient.value = false }

async function load() {
  loading.value = true
  loadError.value = ''
  try {
    const [filters, masters] = await Promise.all([http.get('/ventas/filtros'), http.get('/maestros'), cargarCuentas()])
    clientes.value = filters.data.clientes
    depositos.value = filters.data.depositos ?? []
    maestros.value = masters.data
    form.value.sucursalId = filters.data.sucursales?.[0]?.id ?? ''
    form.value.depositoId = depositoPorDefecto(filters.data.depositos ?? [])
    form.value.alicuotaIvaId = masters.data.alicuotasIva?.[0]?.id ?? ''
    try { blueVenta.value = (await http.get('/cotizaciones/dolares')).data?.blue?.venta ?? null } catch { blueVenta.value = null }
    form.value.cotizacionVenta = blueVenta.value
    form.value.cotizacionEntrega = blueVenta.value
    form.value.cuentaCajaEntregaId = usaCuentasCaja.value ? cajaPorDefecto(cuentasCaja.value) : null
    filasEntrega.value = filasIniciales(form.value.montoEntrega, cuentasCaja.value)
    if (editingId.value) {
      const v = (await http.get(`/ventas/${editingId.value}`)).data
      // Una entrega ya guardada, incluso cero, siempre es una decisión manual:
      // el cálculo automático no debe pisarla mientras se hidrata el formulario.
      entregaModificada.value = true
      ventaMueveStock.value = v.mueveStock ?? true
      form.value = {
        clienteId: v.clienteId, fechaVenta: v.fechaVenta,
        sucursalId: v.sucursalId, depositoId: v.depositoId,
        lineas: v.lineas?.length ? v.lineas : [{
          tipoCespedId: v.tipoCespedId, color: v.color ?? '', cantidadM2: v.cantidadM2,
          precioCompraM2: v.costoCompraUnitario, precioVentaM2: v.precioUnitario, total: v.precioTotal,
        }],
        montoEntrega: v.montoEntrega, formaPago: v.formaPago, cantidadCuotas: v.cantidadCuotas,
        monedaEntrega: v.monedaEntrega ?? 'USD', cotizacionEntrega: v.cotizacionEntrega ?? null,
        cuentaCajaEntregaId: usaCuentasCaja.value ? v.cuentaCajaEntregaId ?? cajaPorDefecto(cuentasCaja.value, v.monedaEntrega ?? 'USD') : null,
        cotizacionVenta: v.cotizacionVenta ?? null,
        estado: v.estado, fechaEntregaEstimada: v.fechaEntregaEstimada, costoEnvio: v.costoEnvio,
        otrosCostos: v.otrosCostos, alicuotaIvaId: v.alicuotaIvaId, observaciones: v.observaciones ?? '',
      }
      filasEntrega.value = filasIniciales(v.montoEntrega ?? 0, cuentasCaja.value, v.partesEntrega)
      originalSinCodigo.value = new Set(form.value.lineas.filter((row: any) => !row.importacionId)
        .map((row: any) => importKey(row).toLowerCase()))
      await Promise.all(form.value.lineas.filter(row => usaCodigo.value && product(row)?.esImportado)
        .map(row => loadImportOptions(row.tipoCespedId, row.color)))
      showProductEntry.value = false
    }
  } catch (e) {
    loadError.value = apiErrorMessage(e, 'No se pudieron cargar los datos necesarios para la venta.')
  } finally {
    loading.value = false
  }
}
async function save() {
  error.value = ''
  if (!form.value.depositoId) { error.value = 'Seleccioná el depósito que entrega el stock.'; return }
  if (!form.value.lineas.length) { error.value = 'Agregá al menos un producto a la venta.'; return }
  const dividida = usaCuentasCaja.value && form.value.montoEntrega > 0
  if (dividida) {
    const problema = resumenPago(filasEntrega.value, form.value.montoEntrega).error
    if (problema) { error.value = problema; return }
    if (requiereCotizacionPagos(filasEntrega.value, cuentasCaja.value) && !(form.value.cotizacionEntrega && form.value.cotizacionEntrega > 0)) {
      error.value = 'Ingresá la cotización del dólar con la que se cobró en pesos.'; return
    }
  } else {
    const currencyError = validarCotizacion(form.value.monedaEntrega, form.value.cotizacionEntrega)
    if (currencyError) { error.value = currencyError; return }
  }
  if (saving.value) return
  saving.value = true
  try {
    const first = form.value.lineas[0]!
    const payload = {
      ...form.value,
      tipoCespedId: first.tipoCespedId, color: first.color,
      cantidadM2: form.value.lineas.reduce((s, x) => s + Number(x.cantidadM2), 0),
      precioUnitario: totalProductos.value / form.value.lineas.reduce((s, x) => s + Number(x.cantidadM2), 0),
      precioTotal: totalProductos.value,
      costoCompraUnitario: form.value.lineas.reduce((s, x) => s + Number(x.precioCompraM2) * Number(x.cantidadM2), 0) / form.value.lineas.reduce((s, x) => s + Number(x.cantidadM2), 0),
      // Con varias cajas la entrega va por partes; la caja y la moneda las definen las partes.
      ...(dividida ? {
        pagosEntrega: pagosPayload(filasEntrega.value), cuentaCajaEntregaId: null, monedaEntrega: null,
        cotizacionEntrega: requiereCotizacionPagos(filasEntrega.value, cuentasCaja.value) ? form.value.cotizacionEntrega : null,
      } : {}),
    }
    editingId.value ? await http.put(`/ventas/${editingId.value}`, payload) : await http.post('/ventas', payload)
    await router.push('/ventas')
  } catch (e: any) {
    error.value = apiErrorMessage(e, 'Revisá los datos ingresados.')
  } finally {
    saving.value = false
  }
}
onMounted(load)
watch(() => form.value.depositoId, (value, previous) => {
  if (!previous || value === previous || loading.value || editingId.value) return
  form.value.lineas = []
  draft.value = line()
  editingLine.value = null
  showProductEntry.value = true
})
watch(() => form.value.cuentaCajaEntregaId, id => {
  const caja = buscarCaja(id)
  if (caja) form.value.monedaEntrega = caja.moneda
})
watch(() => form.value.monedaEntrega, moneda => {
  if (!form.value.cotizacionEntrega) form.value.cotizacionEntrega = form.value.cotizacionVenta ?? blueVenta.value
})
watch([totalVenta, () => form.value.formaPago], () => {
  form.value.montoEntrega = entregaAutomatica(totalVenta.value, form.value.formaPago, entregaModificada.value, form.value.montoEntrega)
})
function markDeliveryEdited() { entregaModificada.value = true }
</script>

<template>
  <section class="page compact-page sale-create-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">Seleccioná el cliente, agregá los productos y acordá el pago.</p>
      <RouterLink to="/ventas">
        <AppButton label="Volver a ventas" severity="secondary" size="small" />
      </RouterLink>
    </div>

    <Message v-if="loading" severity="info" class="mb-3" :closable="false">Cargando datos de la venta…</Message>
    <Message v-else-if="loadError" severity="error" class="mb-3" :closable="false">
      {{ loadError }}
      <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="load" />
    </Message>

    <form v-else @submit.prevent="save">
      <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>

      <Panel class="sale-step mb-3">
        <template #header><span class="font-bold">1. Cliente</span></template>
        <article v-if="showNewClient" class="card inline-form-panel inline-form-panel-wide">
          <NuevoClienteForm
            hint="Se guardará y quedará seleccionado en esta venta."
            @cancel="showNewClient = false"
            @created="clientCreated"
          />
        </article>
        <div v-else class="sale-client-row">
          <div class="field sale-client-field">
            <label>Cliente</label>
            <div class="sale-client-picker">
              <ClienteAutocomplete v-model="form.clienteId" :clientes="clientes" class="flex-1" />
              <AppButton
                v-if="auth.can('clientes', 'crear')"
                type="button"
                severity="secondary"
                size="small"
                tooltip="Nuevo cliente"
                aria-label="Nuevo cliente"
                @click="showNewClient = true"
              >
                <AppIcon :icon="faPlus" />
              </AppButton>
            </div>
          </div>
          <div class="field sale-date-field">
            <label for="fechaVenta">Fecha de venta</label>
            <AppDatePicker id="fechaVenta" v-model="form.fechaVenta" required />
          </div>
        </div>
      </Panel>

      <Panel class="sale-step sale-detail-panel mb-3">
        <template #header>
          <div class="flex justify-content-between align-items-center flex-wrap gap-2 w-full">
            <div>
              <span class="font-bold">2. Detalle de productos</span>
              <small class="block text-color-secondary">
                {{ form.lineas.length ? 'Productos incluidos en esta venta.' : 'Cargá el producto de la venta.' }}
              </small>
            </div>
            <AppButton v-if="form.lineas.length && !showProductEntry" type="button" label="Agregar otro producto"
              severity="secondary" size="small" @click="startNewLine">
              <AppIcon :icon="faPlus" class="mr-1" />
            </AppButton>
          </div>
        </template>

        <div class="field mb-3" style="max-width: min(28rem, 100%)">
          <label for="depositoVenta">Depósito que entrega el stock</label>
          <Select id="depositoVenta" v-model="form.depositoId" :options="opcionesDeposito" option-label="etiqueta"
            option-value="id" placeholder="Seleccionar depósito" :disabled="!!editingId" class="w-full" />
        </div>
        <Message v-if="form.depositoId && !depositoControla" severity="info" class="mb-3" :closable="false">
          Este depósito no controla stock: la venta no descuenta existencias.
        </Message>

        <div v-if="showProductEntry" class="card sale-entry-card">
          <div class="sale-entry">
            <div class="grid formgrid p-fluid sale-entry-grid">
              <div class="field col-12 md:col-4 sale-product-field">
                <label>Producto</label>
                <Select v-model="draft.tipoCespedId" :options="productosDisponibles" option-label="nombre"
                  option-value="id" placeholder="Seleccionar producto" size="small" @change="selectProduct(draft)" />
              </div>
              <div class="field col-6 md:col-2">
                <label>Color</label>
                <Select v-if="product(draft)?.colores?.length" v-model="draft.color" :options="product(draft).colores"
                  placeholder="Seleccionar" size="small" @change="colorChanged(draft)" />
                <InputText v-else model-value="Sin variantes" disabled size="small" />
                <small v-if="draft.tipoCespedId && depositoControla" class="text-color-secondary">Disponible: {{ disponible(draft) }} m²</small>
              </div>
              <div v-if="usaCodigo && product(draft)?.esImportado" class="field col-12 md:col-4">
                <label>Código de importación</label>
                <Select v-model="draft.importacionId" :options="opcionesImportacion(draft)"
                  option-label="opcion" option-value="importacionId" placeholder="Seleccionar código" required size="small" />
              </div>
              <div class="field col-6 md:col-2">
                <label>Metros m²</label>
                <InputNumber v-model="draft.cantidadM2" :min="0.01" :min-fraction-digits="2" :max-fraction-digits="2"
                  size="small" @update:model-value="recalculate(draft)" />
              </div>
              <div class="field col-6 md:col-2">
                <label>Costo / m²</label>
                <InputNumber v-model="draft.precioCompraM2" :min="0.01" :min-fraction-digits="2"
                  :max-fraction-digits="2" size="small" />
              </div>
              <div class="field col-6 md:col-2">
                <label>Venta / m²</label>
                <InputNumber v-model="draft.precioVentaM2" :min="0.01" :min-fraction-digits="2" :max-fraction-digits="2"
                  size="small" @update:model-value="recalculate(draft)" />
              </div>
              <div class="field col-12 md:col-4 highlight-field">
                <label>Total</label>
                <InputNumber v-model="draft.total" :min="0.01" :min-fraction-digits="2" :max-fraction-digits="2"
                  size="small" />
                <small class="text-color-secondary">Cálculo sugerido: {{ money(Number(draft.cantidadM2) *
                  Number(draft.precioVentaM2)) }}</small>
              </div>
            </div>
            <div class="sale-line-actions flex justify-content-end gap-2">
              <AppButton v-if="form.lineas.length" type="button" label="Cancelar" severity="secondary" size="small"
                @click="cancelLine" />
              <AppButton type="button" size="small"
                :tooltip="editingLine !== null ? 'Actualizar producto' : 'Agregar producto'" @click="saveLine">
                <AppIcon :icon="editingLine !== null ? faCheck : faPlus" class="mr-1" />
                {{ editingLine !== null ? 'Actualizar' : 'Agregar producto' }}
              </AppButton>
            </div>
          </div>
        </div>

        <div class="table-panel">
          <DataTable :value="form.lineas" striped-rows class="sale-detail-table">
            <template #empty>
              <div class="text-center py-4 text-color-secondary">Todavía no agregaste productos a la venta.</div>
            </template>
            <Column header="#" style="width: 3rem">
              <template #body="{ index }">{{ index + 1 }}</template>
            </Column>
            <Column header="Producto">
              <template #body="{ data: row }"><b>{{ productName(row.tipoCespedId) }}</b></template>
            </Column>
            <Column header="Color">
              <template #body="{ data: row }">{{ row.color || '—' }}</template>
            </Column>
            <Column header="Importación">
              <template #body="{ data: row }">{{ (importacionOptions[importKey(row)] ?? []).find(x => x.importacionId === row.importacionId)?.etiqueta || '—' }}</template>
            </Column>
            <Column header="Metros" body-class="text-right">
              <template #body="{ data: row }"><span class="num">{{ row.cantidadM2 }} m²</span></template>
            </Column>
            <Column header="Costo / m²" body-class="text-right">
              <template #body="{ data: row }"><span class="num">{{ money(row.precioCompraM2) }}</span></template>
            </Column>
            <Column header="Venta / m²" body-class="text-right">
              <template #body="{ data: row }"><span class="num">{{ money(row.precioVentaM2) }}</span></template>
            </Column>
            <Column header="Total" body-class="text-right">
              <template #body="{ data: row }"><b class="num">{{ money(row.total) }}</b></template>
            </Column>
            <Column header="" style="width: 7rem">
              <template #body="{ index }">
                <div class="flex gap-1">
                  <AppButton text rounded severity="secondary" title="Editar línea" @click="editLine(index)">
                    <AppIcon :icon="faPen" />
                  </AppButton>
                  <AppButton text rounded severity="danger" title="Quitar línea" @click="removeLine(index)">
                    <AppIcon :icon="faTrash" />
                  </AppButton>
                </div>
              </template>
            </Column>
          </DataTable>
        </div>

        <div class="sale-products-total flex justify-content-between align-items-center">
          <span>Subtotal de productos</span>
          <strong>{{ money(totalProductos) }}</strong>
        </div>
      </Panel>

      <Panel class="sale-step mb-3">
        <template #header><span class="font-bold">3. Entrega y pago</span></template>
        <div class="sale-step-body">
          <section class="sale-payment-block">
            <span class="sale-block-label">Estado y cobro</span>
            <div class="grid formgrid p-fluid sale-payment-grid">
              <div class="field col-12 md:col-3">
                <label>Estado</label>
                <Select v-model="form.estado" :options="estados" size="small" />
              </div>
              <div v-if="form.estado === 'Futura'" class="field col-12 md:col-3">
                <label for="fechaEntrega">Entrega estimada</label>
                <AppDatePicker id="fechaEntrega" v-model="form.fechaEntregaEstimada" required />
              </div>
              <div class="field col-12 md:col-3">
                <label>Forma de pago</label>
                <Select v-model="form.formaPago" :options="formasPago" size="small" />
              </div>
              <div v-if="form.formaPago === 'Cuotas'" class="field col-12 md:col-3">
                <label>Cuotas sobre el saldo</label>
                <InputNumber v-model="form.cantidadCuotas" :min="1" :max="60" size="small" required />
              </div>
              <div class="field col-12 md:col-3">
                <label>Entrega inicial</label>
                <InputNumber v-model="form.montoEntrega" :min="0" :max="totalProductos" :min-fraction-digits="2"
                  :max-fraction-digits="2" size="small" required @update:model-value="markDeliveryEdited" />
              </div>
              <div v-if="usaCuentasCaja && form.montoEntrega > 0" class="field col-12 order-last">
                <PagoPorCajas v-model:filas="filasEntrega" v-model:cotizacion="form.cotizacionEntrega" :total="form.montoEntrega"
                  :cuentas="opcionesCajaEntrega" :cotizacion-sugerida="form.cotizacionVenta ?? blueVenta" id-prefix="entrega" />
              </div>
              <div v-else-if="!usaCuentasCaja" class="field col-12 md:col-3">
                <label>Cobrado en</label>
                <Select v-model="form.monedaEntrega" :options="currencyOptions" option-label="label" option-value="value" size="small" />
              </div>
              <div v-if="!usaCuentasCaja && form.monedaEntrega === 'ARS'" class="field col-12 md:col-3">
                <label>Cotización (ARS por USD)</label>
                <InputNumber v-model="form.cotizacionEntrega" :min="0.0001" :min-fraction-digits="2"
                  :max-fraction-digits="4" size="small" required />
                <small v-if="entregaPesos !== null" class="text-color-secondary block mt-1">Equivale a ARS {{ entregaPesos.toLocaleString('es-AR', { minimumFractionDigits: 2 }) }}</small>
              </div>
              <div class="field col-12 md:col-3">
                <label>Dólar del día (referencia)</label>
                <InputNumber v-model="form.cotizacionVenta" :min="0.0001" :min-fraction-digits="2"
                  :max-fraction-digits="4" size="small" />
              </div>
            </div>
            <Message v-if="saldoPendiente > 0" severity="warn" :closable="false" class="mt-2">
              Saldo pendiente: {{ money(saldoPendiente) }}<template v-if="saldoPesos !== null"> (ARS {{ saldoPesos.toLocaleString('es-AR', { minimumFractionDigits: 2 }) }})</template>.
              Después vas a poder registrar los cobros desde Ventas.
            </Message>
          </section>

          <section class="sale-payment-block">
            <span class="sale-block-label">Costos e impuestos</span>
            <div class="grid formgrid p-fluid sale-costs-grid">
              <div class="field col-12 md:col-4">
                <label>Envío</label>
                <InputNumber v-model="form.costoEnvio" :min="0" :min-fraction-digits="2" :max-fraction-digits="2"
                  size="small" />
              </div>
              <div class="field col-12 md:col-4">
                <label>Otros costos</label>
                <InputNumber v-model="form.otrosCostos" :min="0" :min-fraction-digits="2" :max-fraction-digits="2"
                  size="small" />
              </div>
              <div class="field col-12 md:col-4">
                <label>IVA</label>
                <Select v-model="form.alicuotaIvaId" :options="maestros.alicuotasIva" option-label="nombre"
                  option-value="id" size="small" required />
              </div>
            </div>
          </section>

          <div class="field col-12 px-0">
            <label for="observaciones">Observaciones</label>
            <Textarea id="observaciones" v-model="form.observaciones" rows="2" auto-resize />
          </div>

          <div class="sale-final-card">
            <div>
              <span class="text-color-secondary">Total final de la venta</span>
              <strong class="block">{{ money(totalVenta) }}</strong>
              <small v-if="totalPesos !== null" class="block">Total en pesos ≈ ARS {{ totalPesos.toLocaleString('es-AR', { minimumFractionDigits: 2 }) }}</small>
            </div>
            <small>Envío y otros costos impactan rentabilidad, no el importe por productos.</small>
          </div>
        </div>
      </Panel>

      <div class="sale-form-actions flex justify-content-end gap-2">
        <RouterLink to="/ventas">
          <AppButton type="button" label="Cancelar" severity="secondary" size="small" />
        </RouterLink>
        <AppButton type="submit" :label="saving ? 'Guardando…' : editingId ? 'Guardar cambios' : 'Confirmar venta'"
          :loading="saving" size="small" />
      </div>
    </form>

  </section>
</template>
