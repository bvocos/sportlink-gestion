<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import type { AppIconClass } from '@/shared/icons'
import Tag from 'primevue/tag'
import ConfirmDialog from 'primevue/confirmdialog'
import Toast from 'primevue/toast'
import { useConfirm } from 'primevue/useconfirm'
import { useToast } from 'primevue/usetoast'
import AppButton from '@/shared/components/AppButton.vue'
import {
  faBars,
  faCalendarDays,
  faCartShopping,
  faChartColumn,
  faChevronLeft,
  faClipboardList,
  faFileLines,
  faGear,
  faHouse,
  faKey,
  faReceipt,
  faRightFromBracket,
  faTruck,
  faUserGear,
  faUsers,
  faWallet,
  faXmark,
} from '@/shared/icons'
import AppIcon from '@/shared/components/AppIcon.vue'
import { auth } from './auth'
import { revalidarRutaActual } from './router'
import { http } from './shared/api/httpClient'
import DolarBlueWidget from './shared/components/DolarBlueWidget.vue'
import Select from 'primevue/select'
import { branchContext } from './branchContext'
import { gastosEnContabilidad, usaContabilidadActiva, usaImportacionesActivas, usaPedidosActivos } from './sucursalConfig'
import { registerConfirmHandler, registerToastHandler } from '@/shared/feedbackBridge'

const confirm = useConfirm()
const toast = useToast()
registerConfirmHandler((options) => confirm.require(options))
registerToastHandler((options) => toast.add(options))

type NavItem = { to: string; label: string; icon: AppIconClass; permission?: string; action?: string; admin?: boolean }
type NavGroup = { id: string; label: string; items: NavItem[] }

const faStock: AppIconClass = 'fa-solid fa-boxes-stacked'
const faPedidos: AppIconClass = 'fa-solid fa-dolly'
const faFlujo: AppIconClass = 'fa-solid fa-chart-line'
const faPartidas: AppIconClass = 'fa-solid fa-list-check'
const faFormulas: AppIconClass = 'fa-solid fa-square-root-variable'
const faSliders: AppIconClass = 'fa-solid fa-sliders'
const faImportar: AppIconClass = 'fa-solid fa-file-import'

const open = ref(false)
const collapsed = ref(localStorage.getItem('sidebar-collapsed') === 'true')
const mobile = ref(false)
const route = useRoute()
const router = useRouter()
const systemOnline = ref(navigator.onLine)
const sucursales = ref<any[]>([])
const activeSucursalId = computed({
  get: () => branchContext.state.active?.id ?? '',
  set: async value => {
    const selected = sucursales.value.find(x => x.id === value)
    if (!selected) return
    branchContext.select(selected)
    await router.replace('/')
    window.location.reload()
  },
})

const allGroups: NavGroup[] = [
  {
    id: 'comercial',
    label: 'Comercial',
    items: [
      { to: '/', label: 'Inicio', icon: faHouse, permission: 'dashboard' },
      { to: '/ventas', label: 'Ventas', icon: faCartShopping, permission: 'ventas' },
      { to: '/stock', label: 'Stock', icon: faStock, permission: 'stock' },
      { to: '/importaciones', label: 'Importaciones', icon: faClipboardList, permission: 'importaciones' },
      { to: '/pedidos', label: 'Pedidos', icon: faPedidos, permission: 'pedidos' },
      { to: '/presupuestos', label: 'Presupuestos', icon: faFileLines, permission: 'presupuestos' },
      { to: '/entregas', label: 'Entregas', icon: faTruck, permission: 'entregas' },
      { to: '/clientes', label: 'Clientes', icon: faUsers, permission: 'clientes' },
      { to: '/cuotas', label: 'Cuotas', icon: faCalendarDays, permission: 'cuotas' },
    ],
  },
  {
    id: 'finanzas',
    label: 'Finanzas',
    items: [
      { to: '/caja', label: 'Caja', icon: faWallet, permission: 'caja' },
      { to: '/gastos', label: 'Gastos', icon: faReceipt, permission: 'gastos' },
      { to: '/rentabilidad', label: 'Rentabilidad', icon: faChartColumn, permission: 'rentabilidad' },
    ],
  },
  {
    id: 'contabilidad',
    label: 'Contabilidad',
    items: [
      { to: '/contabilidad/flujo', label: 'Flujo diario', icon: faFlujo, permission: 'contabilidad' },
      { to: '/contabilidad/partidas', label: 'Partidas', icon: faPartidas, permission: 'contabilidad' },
      { to: '/contabilidad/formulas', label: 'Fórmulas y enlaces', icon: faFormulas, permission: 'contabilidad' },
      { to: '/contabilidad/configuracion', label: 'Configuración', icon: faSliders, permission: 'contabilidad', action: 'configurar' },
      { to: '/contabilidad/importar', label: 'Importar planilla', icon: faImportar, permission: 'contabilidad', action: 'importar' },
    ],
  },
  {
    id: 'sistema',
    label: 'Sistema',
    items: [
      { to: '/admin', label: 'Productos', icon: faGear, permission: 'administracion' },
      { to: '/usuarios', label: 'Usuarios', icon: faUserGear, admin: true },
      { to: '/sucursales', label: 'Sucursales', icon: faHouse, admin: true },
      { to: '/auditoria', label: 'Auditoría', icon: faClipboardList, admin: true },
    ],
  },
]

const groups = computed(() => allGroups
  .map(group => ({
    ...group,
    items: group.items.filter(item => item.to !== '/importaciones' ||
      usaImportacionesActivas(branchContext.state.active, auth.state.user)).filter(item => item.to !== '/pedidos' ||
      usaPedidosActivos(branchContext.state.active, auth.state.user)).filter(item => !item.to.startsWith('/contabilidad') ||
      usaContabilidadActiva(branchContext.state.active, auth.state.user)).filter(item => item.to !== '/contabilidad/importar' ||
      auth.state.user?.importadorPlanillaHabilitado === true).filter(item => item.to !== '/gastos' ||
      !gastosEnContabilidad(branchContext.state.active, auth.state.user)).filter(item => item.admin
      ? auth.state.user?.rol === 'Administrador'
      : !item.permission || auth.can(item.permission, item.action ?? 'ver')),
  }))
  .filter(group => group.items.length))

const pageTitle = computed(() => (route.meta.title as string | undefined) || 'Sportlink')
const menuExpanded = computed(() => (mobile.value ? open.value : !collapsed.value))
const menuToggleLabel = computed(() => menuExpanded.value ? 'Minimizar menú' : 'Abrir menú')
const initials = computed(() => {
  const parts = (auth.state.user?.nombre || '').trim().split(/\s+/).filter(Boolean)
  return parts.slice(0, 2).map(part => part[0]?.toUpperCase() ?? '').join('') || '?'
})

let connectivityTimer: number | undefined

async function checkSystem() {
  if (!navigator.onLine) { systemOnline.value = false; return }
  try {
    await http.get('/health', { timeout: 3000 })
    systemOnline.value = true
  } catch {
    systemOnline.value = false
  }
}

function setOffline() { systemOnline.value = false }

async function logout() {
  await auth.logout()
  router.push('/login')
}

function syncMobile() {
  mobile.value = window.matchMedia('(max-width: 900px)').matches
}

function toggleSidebar() {
  if (mobile.value) {
    open.value = !open.value
    return
  }
  collapsed.value = !collapsed.value
  localStorage.setItem('sidebar-collapsed', String(collapsed.value))
}

function closeMenu() { open.value = false }

function isActive(to: string) {
  if (to === '/') return route.path === '/'
  return route.path === to || route.path.startsWith(`${to}/`)
}

function onKey(event: KeyboardEvent) {
  if (event.key === 'Escape') closeMenu()
}

async function loadSucursales() {
  if (auth.state.user?.rol === 'Administrador') {
    sucursales.value = (await http.get('/sucursales')).data.filter((x: any) => x.activo)
    const refreshed = sucursales.value.find(x => x.id === branchContext.state.active?.id)
    if (refreshed) branchContext.select(refreshed)
  }
}

onMounted(() => {
  syncMobile()
  window.addEventListener('online', checkSystem)
  window.addEventListener('offline', setOffline)
  window.addEventListener('keydown', onKey)
  window.addEventListener('resize', syncMobile)
  checkSystem()
  connectivityTimer = window.setInterval(checkSystem, 30000)
  loadSucursales()
  auth.startLiveRefresh()
})

onBeforeUnmount(() => {
  window.removeEventListener('online', checkSystem)
  window.removeEventListener('offline', setOffline)
  window.removeEventListener('keydown', onKey)
  window.removeEventListener('resize', syncMobile)
  if (connectivityTimer) window.clearInterval(connectivityTimer)
})

watch(() => route.path, closeMenu)
watch(() => branchContext.state.version, loadSucursales)
// Permisos cambiados en vivo: si la pantalla actual dejó de estar permitida, se sale de ella.
watch(() => auth.state.user, (actual, anterior) => {
  if (actual && anterior && actual.id === anterior.id) void revalidarRutaActual()
})
</script>

<template>
  <ConfirmDialog />
  <Toast position="top-right" />
  <RouterView v-if="route.meta.public || route.meta.passwordChange" />
  <div v-else class="shell" :class="{ 'sidebar-collapsed': collapsed }">
    <div class="shell-overlay" :class="{ open }" @click="closeMenu" />
    <aside :class="{ open }">
      <div class="sidebar-head">
        <div class="brand">
          <img src="/brand/sportlink-logo.png" alt="Sportlink by Empire">
          <AppButton
            v-tooltip.top="'Cerrar menú'"
            class="mobile-close"
            text
            rounded
            aria-label="Cerrar menú"
            @click="closeMenu"
          >
            <AppIcon :icon="faXmark" />
          </AppButton>
        </div>
        <AppButton
          v-tooltip.right="menuToggleLabel"
          class="sidebar-toggle"
          text
          rounded
          :aria-label="menuToggleLabel"
          @click="toggleSidebar"
        >
          <AppIcon v-if="menuExpanded" :icon="faChevronLeft" />
          <AppIcon v-else :icon="faBars" />
        </AppButton>
      </div>
      <nav>
        <div v-for="group in groups" :key="group.id" class="nav-group">
          <span class="nav-label">{{ group.label }}</span>
          <RouterLink
            v-for="item in group.items"
            :key="item.to"
            :to="item.to"
            active-class=""
            exact-active-class=""
            :class="{ 'router-link-active': isActive(item.to) }"
            :title="collapsed ? item.label : undefined"
            @click="closeMenu"
          >
            <AppIcon :icon="item.icon" fixed-width />
            <span>{{ item.label }}</span>
          </RouterLink>
        </div>
      </nav>
      <div class="profile">
        <div class="user-chip" :title="auth.state.user?.nombre">
          <span class="user-avatar">{{ initials }}</span>
          <span class="user-meta">
            <b>{{ auth.state.user?.nombre }}</b>
            <small>{{ auth.state.user?.rol }}</small>
          </span>
        </div>
        <AppButton
          v-tooltip.top="'Cambiar contraseña'"
          class="logout"
          text
          aria-label="Cambiar contraseña"
          @click="router.push({ name: 'cambiar-password' })"
        >
          <AppIcon :icon="faKey" />
          <span>Cambiar contraseña</span>
        </AppButton>
        <AppButton v-tooltip.top="'Salir'" class="logout" text aria-label="Salir" @click="logout">
          <AppIcon :icon="faRightFromBracket" />
          <span>Salir</span>
        </AppButton>
      </div>
    </aside>
    <main>
      <header>
        <AppButton
          v-if="mobile"
          class="header-menu-toggle"
          text
          rounded
          :aria-label="open ? 'Cerrar menú' : 'Abrir menú'"
          @click="toggleSidebar"
        >
          <AppIcon :icon="open ? faXmark : faBars" />
        </AppButton>
        <div class="header-context">
          <small>Sportlink by Empire</small>
          <h1>{{ pageTitle }}</h1>
        </div>
        <div class="header-tools">
          <Select v-if="auth.state.user?.rol === 'Administrador' && branchContext.state.active"
            v-model="activeSucursalId" :options="sucursales" option-label="nombre" option-value="id"
            class="branch-selector" aria-label="Sucursal activa" />
          <Tag
            :severity="systemOnline ? 'success' : 'danger'"
            :value="systemOnline ? 'Sistema disponible' : 'Sin conexión'"
            class="online-tag"
          />
        </div>
      </header>
      <RouterView />
    </main>
    <DolarBlueWidget />
  </div>
</template>

<style scoped>
.online-tag :deep(.p-tag) {
  font-weight: 700;
}

.header-menu-toggle :deep(.p-button) {
  width: 2.25rem;
  height: 2.25rem;
  color: #285c3d;
}
</style>
