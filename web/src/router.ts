import { createRouter, createWebHistory } from 'vue-router'
import { auth } from './auth'
import { branchContext } from './branchContext'
import { usaImportacionesActivas, usaPedidosActivos } from './sucursalConfig'

const permissionRoutes: Record<string, string> = {
  dashboard: '/',
  ventas: '/ventas',
  presupuestos: '/presupuestos',
  entregas: '/entregas',
  clientes: '/clientes',
  cuotas: '/cuotas',
  caja: '/caja',
  stock: '/stock',
  gastos: '/gastos',
  rentabilidad: '/rentabilidad',
  administracion: '/admin'
}

const routes = [
  { path: '/login', name: 'login', component: () => import('./views/LoginView.vue'), meta: { public: true, title: 'Ingresar' } },
  { path: '/cambiar-password', name: 'cambiar-password', component: () => import('./views/ChangePasswordView.vue'), meta: { passwordChange: true, title: 'Cambiar contraseña' } },
  { path: '/seleccionar-sucursal', name: 'seleccionar-sucursal', component: () => import('./views/SeleccionarSucursalView.vue'), meta: { admin: true, branchSelection: true, title: 'Seleccionar sucursal' } },
  { path: '/sin-acceso', name: 'sin-acceso', component: () => import('./views/NoAccessView.vue'), meta: { title: 'Sin acceso' } },
  { path: '/', component: () => import('./views/DashboardView.vue'), meta: { permission: 'dashboard', title: 'Inicio' } },
  { path: '/ventas', component: () => import('./views/VentasView.vue'), meta: { permission: 'ventas', title: 'Ventas' } },
  { path: '/ventas/nueva', component: () => import('./views/NuevaVentaView.vue'), meta: { permission: 'ventas', title: 'Nueva venta' } },
  { path: '/ventas/:id/editar', component: () => import('./views/NuevaVentaView.vue'), meta: { permission: 'ventas', title: 'Editar venta' } },
  { path: '/stock', name: 'stock', component: () => import('./views/StockView.vue'), meta: { permission: 'stock', title: 'Stock' } },
  { path: '/importaciones', name: 'importaciones', component: () => import('./views/ImportacionesView.vue'), meta: { permission: 'stock', title: 'Importaciones' } },
  { path: '/importaciones/recepcion', component: () => import('./views/RecepcionImportacionView.vue'), meta: { permission: 'stock', action: 'crear', title: 'Nueva recepción' } },
  { path: '/importaciones/:id/recepcion', component: () => import('./views/RecepcionImportacionView.vue'), meta: { permission: 'stock', action: 'crear', title: 'Agregar mercadería' } },
  { path: '/pedidos', name: 'pedidos', component: () => import('./views/PedidosView.vue'), meta: { permission: 'stock', title: 'Pedidos' } },
  { path: '/pedidos/nuevo', component: () => import('./views/PedidoFormView.vue'), meta: { permission: 'stock', action: 'crear', title: 'Nuevo pedido' } },
  { path: '/pedidos/:id/editar', component: () => import('./views/PedidoFormView.vue'), meta: { permission: 'stock', action: 'editar', title: 'Editar pedido' } },
  { path: '/pedidos/:id/recibir', component: () => import('./views/RecepcionPedidoView.vue'), meta: { permission: 'stock', action: 'crear', title: 'Recibir pedido' } },
  { path: '/presupuestos', component: () => import('./views/PresupuestosView.vue'), meta: { permission: 'presupuestos', title: 'Presupuestos' } },
  { path: '/presupuestos/nuevo', component: () => import('./views/NuevoPresupuestoView.vue'), meta: { permission: 'presupuestos', title: 'Nuevo presupuesto' } },
  { path: '/presupuestos/:id/editar', component: () => import('./views/NuevoPresupuestoView.vue'), meta: { permission: 'presupuestos', title: 'Editar presupuesto' } },
  { path: '/entregas', component: () => import('./views/EntregasView.vue'), meta: { permission: 'entregas', title: 'Entregas' } },
  { path: '/clientes', component: () => import('./views/ClientesView.vue'), meta: { permission: 'clientes', title: 'Clientes' } },
  { path: '/cuotas', component: () => import('./views/CuotasView.vue'), meta: { permission: 'cuotas', title: 'Cuotas' } },
  { path: '/caja', component: () => import('./views/CajaView.vue'), meta: { permission: 'caja', title: 'Caja' } },
  { path: '/gastos', component: () => import('./views/GastosView.vue'), meta: { permission: 'gastos', title: 'Gastos' } },
  { path: '/rentabilidad', component: () => import('./views/RentabilidadView.vue'), meta: { permission: 'rentabilidad', title: 'Rentabilidad' } },
  { path: '/admin', component: () => import('./views/AdminView.vue'), meta: { permission: 'administracion', title: 'Productos' } },
  { path: '/usuarios', component: () => import('./views/UsuariosView.vue'), meta: { admin: true, title: 'Usuarios' } },
  { path: '/sucursales', component: () => import('./views/SucursalesView.vue'), meta: { admin: true, title: 'Sucursales' } },
  { path: '/auditoria', component: () => import('./views/AuditoriaView.vue'), meta: { admin: true, title: 'Auditoría' } }
]

function landingPage() {
  const user = auth.state.user
  if (!user) return '/login'
  if (user.debeCambiarPassword) return '/cambiar-password'
  if (user.rol === 'Administrador') return '/'
  const permission = Object.keys(permissionRoutes).find(value => auth.can(value, 'ver'))
  return permission ? permissionRoutes[permission] : '/sin-acceso'
}

const router = createRouter({ history: createWebHistory(), routes })

router.beforeEach(async to => {
  if (!auth.state.checked) await auth.check()

  if (to.meta.public)
    return auth.state.user ? landingPage() : true
  if (!auth.state.user)
    return { name: 'login' }
  if (auth.state.user.debeCambiarPassword && !to.meta.passwordChange)
    return { name: 'cambiar-password' }
  // Cualquier usuario puede cambiar su contraseña cuando quiera (no solo cuando es obligatorio).
  if (to.meta.passwordChange)
    return true
  if (to.meta.admin && auth.state.user.rol !== 'Administrador')
    return landingPage()
  if (auth.state.user.rol === 'Administrador' && !branchContext.state.active && !to.meta.branchSelection)
    return { name: 'seleccionar-sucursal' }
  if (to.meta.branchSelection)
    return auth.state.user.rol === 'Administrador' ? true : landingPage()
  if (to.path.startsWith('/importaciones') &&
      !usaImportacionesActivas(branchContext.state.active, auth.state.user))
    return landingPage()
  if (to.path.startsWith('/pedidos') &&
      !usaPedidosActivos(branchContext.state.active, auth.state.user))
    return landingPage()

  const permission = to.meta.permission as string | undefined
  if (permission && !auth.can(permission, 'ver'))
    return landingPage()
  const action = to.meta.action as string | undefined
  if (permission && action && !auth.can(permission, action))
    return landingPage()
  return true
})

router.afterEach(to => {
  const title = to.meta.title as string | undefined
  document.title = title ? `${title} · Sportlink by Empire` : 'Sportlink by Empire'
})

export default router
