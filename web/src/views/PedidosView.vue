<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import AppButton from '@/shared/components/AppButton.vue'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import Dialog from 'primevue/dialog'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Select from 'primevue/select'
import Tag from 'primevue/tag'
import Textarea from 'primevue/textarea'
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { auth } from '@/auth'
import { notify } from '@/shared/uiFeedback'
import { ESTADO_SEVERITY, formatM2, tipoDiferencia, type EstadoPedido } from '@/pedidos'
import { accionPedido, copiarTexto, descargarPdf, eliminarPedido } from '@/pedidosApi'

const route = useRoute(), router = useRouter()
const items = ref<any[]>([]), total = ref(0), page = ref(1), pageSize = ref(20)
const buscar = ref(''), estado = ref<EstadoPedido | null>(null)
const loading = ref(false), error = ref('')
const detail = ref<any | null>(null)
const cancelVisible = ref(false), cancelTarget = ref<any | null>(null), motivo = ref(''), busy = ref(false)
const estados: EstadoPedido[] = ['Abierto', 'Enviado', 'Recibido', 'Cancelado']
const dateFormat = new Intl.DateTimeFormat('es-AR', { timeZone: 'UTC' })
const formatDate = (value: string) => value ? dateFormat.format(new Date(`${value}T00:00:00Z`)) : '—'
const formatDateTime = (value: string | null) => value ? new Date(value).toLocaleString('es-AR') : '—'
const puedeEditar = computed(() => auth.can('pedidos', 'editar'))
const puedeCrear = computed(() => auth.can('pedidos', 'crear'))
const puedeRecibir = computed(() => auth.can('pedidos', 'recibir'))
const puedeCancelar = computed(() => auth.can('pedidos', 'cancelar'))
const puedeEliminar = computed(() => auth.can('pedidos', 'eliminar'))
const activo = (x: any) => x.estado === 'Abierto' || x.estado === 'Enviado'
const eliminable = (x: any) => x.estado === 'Abierto' && !x.fechaEnvio
const diferenciaClase = (linea: any) => linea.cantidadRecibidaM2 == null ? '' : `ped-diff-${tipoDiferencia(linea.cantidadPedidaM2, linea.cantidadRecibidaM2)}`

async function load() {
  loading.value = true; error.value = ''
  try {
    const { data } = await http.get('/pedidos', { params: { buscar: buscar.value || undefined, estado: estado.value || undefined, page: page.value, pageSize: pageSize.value } })
    items.value = data.items; total.value = data.total
  } catch (e) { error.value = apiErrorMessage(e, 'No se pudieron cargar los pedidos.') }
  finally { loading.value = false }
}
async function openDetail(id: string) {
  try { detail.value = (await http.get(`/pedidos/${id}`)).data; router.replace({ query: { ...route.query, detalle: id } }) }
  catch (e) { notify(apiErrorMessage(e, 'No se pudo cargar el pedido.')) }
}
function closeDetail() { detail.value = null; const { detalle: _, ...query } = route.query; router.replace({ query }) }
async function refresh() { await load(); if (detail.value) await openDetail(detail.value.id) }

async function enviar(x: any) { if (await accionPedido(`/pedidos/${x.id}/enviar`, 'No se pudo marcar el pedido como enviado.')) { notify(`Pedido N° ${x.numero} marcado como enviado.`, 'success'); await refresh() } }
async function reabrir(x: any) { if (await accionPedido(`/pedidos/${x.id}/reabrir`, 'No se pudo reabrir el pedido.')) { notify(`Pedido N° ${x.numero} reabierto.`, 'success'); await refresh() } }
function pedirCancelacion(x: any) { cancelTarget.value = x; motivo.value = ''; cancelVisible.value = true }
async function cancelar() {
  if (!cancelTarget.value || busy.value) return
  busy.value = true
  try {
    if (await accionPedido(`/pedidos/${cancelTarget.value.id}/cancelar`, 'No se pudo cancelar el pedido.', { motivo: motivo.value || null })) {
      notify(`Pedido N° ${cancelTarget.value.numero} cancelado.`, 'success'); cancelVisible.value = false; await refresh()
    }
  } finally { busy.value = false }
}
async function eliminar(x: any) { if (await eliminarPedido(x.id, x.numero)) { if (detail.value?.id === x.id) closeDetail(); await load() } }
async function copiar(x: any) {
  const pedido = detail.value?.id === x.id ? detail.value : (await http.get(`/pedidos/${x.id}`)).data
  await copiarTexto(pedido)
}
function filtrar() { page.value = 1; load() }

onMounted(async () => {
  await load()
  const detalle = route.query.detalle as string | undefined
  if (detalle) await openDetail(detalle)
})
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center gap-2 flex-wrap">
      <p class="page-desc text-color-secondary m-0">Pedidos de mercadería al proveedor. Al recibirlos se ingresa el stock por color.</p>
      <AppButton label="Nuevo pedido" icon="pi pi-plus" size="small" :no-permission="!puedeCrear" @click="router.push('/pedidos/nuevo')" />
    </div>
    <div class="ped-filters mb-3">
      <InputText v-model="buscar" placeholder="N°, proveedor, producto o nota" @keyup.enter="filtrar" />
      <Select v-model="estado" :options="estados" placeholder="Todos los estados" show-clear @change="filtrar" />
      <AppButton label="Buscar" severity="secondary" @click="filtrar" />
    </div>
    <Message v-if="error" severity="error" :closable="false">{{ error }}</Message>
    <DataTable :value="items" :loading="loading" lazy paginator :rows="pageSize" :total-records="total" class="ped-table"
      @page="e => { page = e.page + 1; pageSize = e.rows; load() }">
      <template #empty><div class="text-center py-4 text-color-secondary">No hay pedidos para mostrar.</div></template>
      <Column header="N°"><template #body="{ data }"><b>{{ data.numero }}</b></template></Column>
      <Column header="Fecha"><template #body="{ data }">{{ formatDate(data.fecha) }}</template></Column>
      <Column field="proveedor" header="Proveedor" />
      <Column header="Estado"><template #body="{ data }"><Tag :value="data.estado" :severity="ESTADO_SEVERITY[data.estado as EstadoPedido]" /></template></Column>
      <Column header="Total" body-class="imp-number"><template #body="{ data }">{{ formatM2(data.totalM2) }}</template></Column>
      <Column header="" body-class="imp-actions">
        <template #body="{ data }">
          <div class="imp-actions">
            <AppButton text rounded size="small" icon="pi pi-eye" aria-label="Ver pedido" @click="openDetail(data.id)" />
            <AppButton v-if="puedeEditar && activo(data)" text rounded size="small" icon="pi pi-pencil" aria-label="Editar pedido" @click="router.push(`/pedidos/${data.id}/editar`)" />
            <AppButton v-if="puedeEditar && data.estado === 'Abierto'" text rounded size="small" icon="pi pi-send" aria-label="Marcar como enviado" @click="enviar(data)" />
            <AppButton v-if="puedeRecibir && activo(data)" text rounded size="small" icon="pi pi-inbox" aria-label="Recibir mercadería" @click="router.push(`/pedidos/${data.id}/recibir`)" />
            <AppButton text rounded size="small" icon="pi pi-file-pdf" aria-label="Descargar PDF" @click="descargarPdf(data.id, data.numero)" />
            <AppButton v-if="puedeCancelar && activo(data)" text rounded size="small" severity="secondary" icon="pi pi-ban" aria-label="Cancelar pedido" @click="pedirCancelacion(data)" />
            <AppButton v-if="puedeEliminar && eliminable(data)" text rounded size="small" severity="danger" icon="pi pi-trash" aria-label="Eliminar pedido" @click="eliminar(data)" />
          </div>
        </template>
      </Column>
    </DataTable>

    <Dialog :visible="!!detail" modal :header="detail ? `Pedido N° ${detail.numero}` : 'Pedido'" :style="{ width: '64rem', maxWidth: '96vw' }"
      :content-style="{ maxHeight: '85vh', overflowY: 'auto' }" @update:visible="value => { if (!value) closeDetail() }">
      <template v-if="detail">
        <div class="imp-detail-summary">
          <div><small>Estado</small><Tag class="block w-max" :value="detail.estado" :severity="ESTADO_SEVERITY[detail.estado as EstadoPedido]" /></div>
          <div><small>Fecha</small><strong class="block">{{ formatDate(detail.fecha) }}</strong></div>
          <div><small>Proveedor</small><strong class="block">{{ detail.proveedor }}</strong></div>
          <div><small>Total pedido</small><strong class="block">{{ formatM2(detail.totalM2) }}</strong></div>
          <div v-if="detail.fechaEnvio"><small>Enviado</small><span class="block">{{ formatDateTime(detail.fechaEnvio) }}</span></div>
          <div v-if="detail.estado === 'Recibido'"><small>Recibido</small><span class="block">{{ formatDateTime(detail.fechaRecepcion) }}</span></div>
          <div v-if="detail.estado === 'Recibido'"><small>Depósito</small><strong class="block">{{ detail.depositoRecepcionNombre || '—' }}</strong></div>
          <div v-if="detail.estado === 'Recibido'"><small>Total recibido</small><strong class="block">{{ formatM2(detail.totalRecibidoM2) }}</strong></div>
          <div v-if="detail.observaciones" class="ped-span"><small>Observaciones</small><span class="block">{{ detail.observaciones }}</span></div>
          <div v-if="detail.estado === 'Cancelado'" class="ped-span"><small>Motivo de cancelación</small><span class="block">{{ detail.motivoCancelacion || '—' }}</span></div>
        </div>
        <div class="ped-detail-actions">
          <AppButton label="Copiar texto" icon="pi pi-copy" severity="secondary" size="small" @click="copiar(detail)" />
          <AppButton label="Descargar PDF" icon="pi pi-file-pdf" severity="secondary" size="small" @click="descargarPdf(detail.id, detail.numero)" />
          <AppButton v-if="puedeEditar && activo(detail)" label="Editar" icon="pi pi-pencil" severity="secondary" size="small" @click="router.push(`/pedidos/${detail.id}/editar`)" />
          <AppButton v-if="puedeEditar && detail.estado === 'Abierto'" label="Marcar como enviado" icon="pi pi-send" size="small" @click="enviar(detail)" />
          <AppButton v-if="puedeEditar && detail.estado === 'Enviado'" label="Reabrir" icon="pi pi-replay" severity="secondary" size="small" @click="reabrir(detail)" />
          <AppButton v-if="puedeRecibir && activo(detail)" label="Recibir mercadería" icon="pi pi-inbox" size="small" @click="router.push(`/pedidos/${detail.id}/recibir`)" />
          <AppButton v-if="puedeCancelar && activo(detail)" label="Cancelar pedido" severity="danger" text size="small" @click="pedirCancelacion(detail)" />
        </div>
        <DataTable :value="detail.lineas" class="imp-detail-table">
          <template #empty><div class="text-center py-3 text-color-secondary">El pedido todavía no tiene productos.</div></template>
          <Column field="producto" header="Producto" />
          <Column header="Color"><template #body="{ data }">{{ data.color || '—' }}</template></Column>
          <Column header="Pedido" body-class="imp-number"><template #body="{ data }">{{ formatM2(data.cantidadPedidaM2) }}</template></Column>
          <template v-if="detail.estado === 'Recibido'">
            <Column header="Recibido" body-class="imp-number"><template #body="{ data }">{{ formatM2(data.cantidadRecibidaM2 ?? 0) }}</template></Column>
            <Column header="Diferencia" body-class="imp-number">
              <template #body="{ data }"><b :class="diferenciaClase(data)">{{ data.diferenciaM2 > 0 ? '+' : '' }}{{ formatM2(data.diferenciaM2 ?? 0) }}</b></template>
            </Column>
          </template>
          <Column header="Nota"><template #body="{ data }">{{ data.nota || (data.cantidadPedidaM2 === 0 ? 'No estaba pedido' : '') }}</template></Column>
        </DataTable>
      </template>
    </Dialog>

    <Dialog v-model:visible="cancelVisible" modal header="Cancelar pedido" :style="{ width: '32rem', maxWidth: '95vw' }">
      <form class="p-fluid" @submit.prevent="cancelar">
        <p class="mt-0">¿Cancelar el pedido N° {{ cancelTarget?.numero }}? Después no se podrá editar ni recibir.</p>
        <div class="field"><label for="ped-motivo">Motivo (opcional)</label><Textarea id="ped-motivo" v-model="motivo" maxlength="500" rows="3" /></div>
        <div class="flex justify-content-end gap-2">
          <AppButton type="button" label="Volver" severity="secondary" @click="cancelVisible = false" />
          <AppButton type="submit" label="Cancelar pedido" severity="danger" :loading="busy" />
        </div>
      </form>
    </Dialog>
  </section>
</template>
