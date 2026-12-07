import { http } from '@/shared/api/httpClient'
import { notify } from '@/shared/uiFeedback'
import type { EstadoSeguimiento } from '@/seguimientoPresupuestos'

export const SEGUIMIENTO_CAMBIADO = 'seguimiento-presupuestos-cambiado'

/** Avisa a la pantalla (listado, tarjeta del inicio) que cambió algún seguimiento. */
export function avisarCambio() {
  window.dispatchEvent(new CustomEvent(SEGUIMIENTO_CAMBIADO))
}

export async function cargarEstados(incluirInactivos = false): Promise<EstadoSeguimiento[]> {
  return (await http.get('/presupuestos/seguimiento/estados', { params: { incluirInactivos } })).data
}

export async function confirmarCompra(presupuestoId: string) {
  const r = (await http.post(`/presupuestos/${presupuestoId}/contactos/confirmar-compra`)).data
  avisarCambio()
  return r as { id: string; estado: string; nota: string }
}

/** Copia el texto al portapapeles (sin integraciones de mensajería: se pega donde el vendedor quiera). */
export async function copiar(texto: string, que: string) {
  if (!texto) return
  try {
    if (navigator.clipboard?.writeText) await navigator.clipboard.writeText(texto)
    else {
      const area = document.createElement('textarea')
      area.value = texto; area.setAttribute('readonly', ''); area.style.position = 'fixed'; area.style.opacity = '0'
      document.body.appendChild(area); area.select(); document.execCommand('copy'); area.remove()
    }
    notify(`${que} copiado.`, 'success')
  } catch { notify('No se pudo copiar. Probá desde otro navegador.') }
}
