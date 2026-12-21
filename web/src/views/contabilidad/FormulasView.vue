<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import Column from 'primevue/column'
import DataTable from 'primevue/datatable'
import InputText from 'primevue/inputtext'
import Message from 'primevue/message'
import Tag from 'primevue/tag'
import AppButton from '@/shared/components/AppButton.vue'
import { apiErrorMessage } from '@/shared/api/httpClient'
import { cargarCatalogo, type CatalogoContable } from '@/contabilidad/api'
import { filtrarEnlaces, filtrarFormulas } from '@/contabilidad/contabilidad'

const catalogo = ref<CatalogoContable | null>(null)
const loading = ref(false)
const loadError = ref('')
const buscar = ref('')

const formulas = computed(() => filtrarFormulas(catalogo.value?.formulas ?? [], buscar.value))
const enlaces = computed(() => filtrarEnlaces(catalogo.value?.enlaces ?? [], buscar.value))

async function load() {
  loading.value = true
  loadError.value = ''
  try {
    catalogo.value = await cargarCatalogo()
  } catch (e: any) {
    loadError.value = apiErrorMessage(e, 'No se pudo cargar el catálogo de fórmulas.')
  } finally {
    loading.value = false
  }
}

function irA(id: string) {
  document.getElementById(`formula-${id}`)?.scrollIntoView({ behavior: 'smooth', block: 'center' })
}

onMounted(load)
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-2">
      <p class="page-desc text-color-secondary m-0">
        Cómo se calcula cada número del flujo, de dónde sale cada columna y a qué parte de la planilla corresponde.
      </p>
      <span class="p-input-icon-left formulas-buscar">
        <InputText v-model="buscar" type="search" size="small" placeholder="Buscar fórmula, columna o fuente" aria-label="Buscar fórmulas y enlaces" />
      </span>
    </div>

    <Message v-if="loadError" severity="error" class="mb-3" :closable="false">
      {{ loadError }}
      <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="load()" />
    </Message>

    <template v-else>
      <h3 class="formulas-titulo">Fórmulas</h3>
      <p v-if="!loading && !formulas.length" class="text-color-secondary">Ninguna fórmula coincide con la búsqueda.</p>
      <div class="formulas-grid">
        <article v-for="f in formulas" :id="`formula-${f.id}`" :key="f.id" class="card formula-card">
          <header class="flex align-items-center gap-2 flex-wrap">
            <Tag :value="f.id" severity="secondary" />
            <b>{{ f.nombre }}</b>
            <Tag v-if="f.deApoyo" value="De apoyo" severity="info" />
          </header>
          <p>{{ f.explicacion }}</p>
          <code>{{ f.expresion }}</code>
          <dl>
            <dt>De dónde sale</dt><dd>{{ f.fuentes }}</dd>
            <dt>Ejemplo</dt><dd>{{ f.ejemplo }}</dd>
            <dt>En la planilla</dt><dd>{{ f.equivalentePlanilla }}</dd>
            <template v-if="f.diferenciaConPlanilla">
              <dt>Diferencia con la planilla</dt><dd class="formula-diferencia">{{ f.diferenciaConPlanilla }}</dd>
            </template>
          </dl>
        </article>
      </div>

      <h3 class="formulas-titulo">Enlaces: de dónde sale cada columna</h3>
      <div class="table-panel">
        <DataTable :value="enlaces" :loading="loading" size="small" striped-rows scrollable>
          <template #empty><p class="text-center text-color-secondary">Ningún enlace coincide con la búsqueda.</p></template>
          <Column header="Columna"><template #body="{ data: e }"><b>{{ e.etiqueta }}</b></template></Column>
          <Column field="tramo" header="Tramo" />
          <Column field="fuente" header="Fuente" />
          <Column field="filtro" header="Qué se toma" body-class="cell-wrap" />
          <Column header="Fórmula">
            <template #body="{ data: e }">
              <button type="button" class="link-button" @click="irA(e.formulaId)">{{ e.formulaId }}</button>
            </template>
          </Column>
          <Column field="equivalentePlanilla" header="Equivalente en la planilla" body-class="cell-wrap" />
        </DataTable>
      </div>
    </template>
  </section>
</template>

<style scoped>
.formulas-buscar { min-width: min(340px, 100%); }
.formulas-buscar input { width: 100%; }
.formulas-titulo { font: 800 17px Manrope, sans-serif; margin: 18px 0 10px; color: #173f32; }
.formulas-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(340px, 1fr)); gap: 12px; }
.formula-card { padding: 14px 16px; font-size: 13px; }
.formula-card p { margin: 8px 0; }
.formula-card code { display: block; white-space: pre-wrap; background: #f3f6f1; border-radius: 6px; padding: 6px 8px; font-size: 12px; }
.formula-card dl { margin: 8px 0 0; }
.formula-card dt { font-weight: 700; font-size: 11px; color: #5c6f65; text-transform: uppercase; letter-spacing: .04em; margin-top: 6px; }
.formula-card dd { margin: 0; }
.formula-diferencia { color: #8a5a12; }
</style>
