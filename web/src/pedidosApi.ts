// Acciones de Pedidos compartidas entre el listado y el detalle (HTTP + navegador).
import { http, apiErrorMessage } from '@/shared/api/httpClient'
import { confirmAction, notify } from '@/shared/uiFeedback'
import { numeroPedido, textoParaCopiar, type PedidoParaCompartir } from '@/pedidos'

export async function descargarPdf(id: string, numero: number) {
  try {
    const response = await http.get(`/pedidos/${id}/pdf`, { responseType: 'blob' })
    const url = URL.createObjectURL(new Blob([response.data], { type: 'application/pdf' }))
    const link = document.createElement('a')
    link.href = url; link.download = `Pedido-${numeroPedido(numero)}.pdf`
    document.body.appendChild(link); link.click(); link.remove()
    setTimeout(() => URL.revokeObjectURL(url), 10_000)
  } catch (e) { notify(apiErrorMessage(e, 'No se pudo descargar el PDF del pedido.')) }
}

export async function copiarTexto(pedido: PedidoParaCompartir) {
  const texto = textoParaCopiar(pedido)
  try {
    if (navigator.clipboard?.writeText) await navigator.clipboard.writeText(texto)
    else {
      const area = document.createElement('textarea')
      area.value = texto; area.setAttribute('readonly', ''); area.style.position = 'fixed'; area.style.opacity = '0'
      document.body.appendChild(area); area.select(); document.execCommand('copy'); area.remove()
    }
    notify('Texto del pedido copiado. Pegalo en WhatsApp o en un mail.', 'success')
  } catch { notify('No se pudo copiar el texto. Probá desde otro navegador.') }
}

/** Ejecuta una acción de estado y devuelve true si salió bien. */
export async function accionPedido(url: string, error: string, body?: unknown) {
  try { await http.post(url, body ?? null); return true }
  catch (e) { notify(apiErrorMessage(e, error)); return false }
}

export async function eliminarPedido(id: string, numero: number) {
  if (!await confirmAction({ title: 'Eliminar pedido', message: `¿Eliminar el pedido N° ${numero}?`, confirmText: 'Eliminar', danger: true })) return false
  try { await http.delete(`/pedidos/${id}`); notify(`Pedido N° ${numero} eliminado.`, 'success'); return true }
  catch (e) { notify(apiErrorMessage(e, 'No se pudo eliminar el pedido.')); return false }
}
