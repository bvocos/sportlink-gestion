<script setup lang="ts">
import { computed, ref, onMounted } from "vue";
import AppButton from "@/shared/components/AppButton.vue";
import Column from "primevue/column";
import DataTable from "primevue/datatable";
import Dialog from "primevue/dialog";
import InputNumber from "primevue/inputnumber";
import Select from "primevue/select";
import Message from "primevue/message";
import Tag from "primevue/tag";
import Textarea from "primevue/textarea";
import { http, apiErrorMessage } from "@/shared/api/httpClient";
import { formatCurrency as money } from "@/shared/formatters";
import { downloadCsv } from "@/shared/csv";
import { auth } from "@/auth";
import { branchContext } from "@/branchContext";
import { TABLE_ROWS, TABLE_ROWS_OPTIONS } from "@/shared/tablePagination";
import { montoEnUsd, validarCotizacion, type MonedaCaja } from "@/monedaCaja";
import {
  cajaPorDefecto, calcularTransferencia, etiquetaCaja, motivoBancoBloqueado, opcionesMovimientoManual, opcionesTransferencia, puedeMoverCaja,
  requiereCotizacion, useCuentasCaja, type CuentaCaja, type TipoMovimientoManual,
} from "@/cuentasCaja";

const activeBranchName = computed(() => branchContext.state.active?.nombre ?? auth.state.user?.sucursalNombre);
const hasActiveBranch = computed(() => Boolean(branchContext.state.active?.id ?? auth.state.user?.sucursalId));
const esAdmin = computed(() => auth.state.user?.rol === "Administrador");
const { usaCuentasCaja, cargar: cargarCuentas } = useCuentasCaja();
const data = ref<any>({ saldo: 0, movimientos: [], cuentas: [] }),
  show = ref(false),
  error = ref(""),
  loadError = ref(""),
  loading = ref(false),
  editingMovement = ref<any | null>(null),
  observation = ref(""),
  observationError = ref("");
const form = ref({
  tipo: "Ingreso" as TipoMovimientoManual, monto: 0, concepto: "", moneda: "USD" as MonedaCaja, cotizacion: null as number | null,
  cuentaCajaId: null as string | null,
});
const saving = ref(false);
const blueVenta = ref<number | null>(null);
const TODAS = "todas";
const filtroCuenta = ref(TODAS);
const moneyArs = new Intl.NumberFormat("es-AR", { style: "currency", currency: "ARS" });
const currencyOptions = [{ label: "Dólares", value: "USD" }, { label: "Pesos", value: "ARS" }];

// Con varias cajas: la caja elegida define la moneda; sin ellas, sigue el selector de moneda de siempre.
const cuentas = computed<CuentaCaja[]>(() => data.value.cuentas ?? []);
const cuentasActivas = computed(() => cuentas.value.filter(x => x.activa !== false));
const puedeIngresarBanco = computed(() => auth.can("caja", "ingresarBanco"));
const puedeMover = (cuenta: CuentaCaja | null, tipo: TipoMovimientoManual) =>
  puedeMoverCaja(cuenta, esAdmin.value, tipo, puedeIngresarBanco.value);
const opcionesMovimiento = computed(() => opcionesMovimientoManual(cuentas.value, esAdmin.value, form.value.tipo, puedeIngresarBanco.value));
const opcionesOrigen = computed(() => opcionesTransferencia(cuentas.value));
const opcionesFiltro = computed(() => [{ id: TODAS, etiqueta: "Todas las cajas" },
  ...cuentas.value.map(x => ({ id: x.id, etiqueta: etiquetaCaja(x) }))]);
const cuentaForm = computed(() => cuentas.value.find(x => x.id === form.value.cuentaCajaId) ?? null);
const monedaForm = computed<MonedaCaja>(() => usaCuentasCaja.value ? cuentaForm.value?.moneda ?? "USD" : form.value.moneda);
const equivalentUsd = computed(() => montoEnUsd(form.value.monto, monedaForm.value, form.value.cotizacion));
const hayBanco = computed(() => !esAdmin.value && cuentasActivas.value.some(x => x.tipo === "Banco"));
// En el diálogo: hay cajas de banco que no puede usar en este tipo de movimiento (al ingresar con permiso, ninguna).
const hayBancoBloqueado = computed(() => hayBanco.value && !puedeMover({ tipo: "Banco" } as CuentaCaja, form.value.tipo));

// Con varias cajas conviven dólares y pesos: el código de moneda evita confundir dos "$".
function formatSaldo(valor: number, moneda: MonedaCaja) {
  return new Intl.NumberFormat("es-AR", { style: "currency", currency: moneda, currencyDisplay: "code" }).format(valor ?? 0);
}

async function load() {
  loading.value = true;
  loadError.value = "";
  try {
    data.value = (await http.get("/caja", { params: filtroCuenta.value !== TODAS ? { cuentaId: filtroCuenta.value } : {} })).data;
  } catch (e: any) {
    loadError.value = apiErrorMessage(e, "No se pudo cargar la caja.");
  } finally {
    loading.value = false;
  }
}

function openForm(tipo: "Ingreso" | "Retiro") {
  const disponibles = cuentasActivas.value.filter(x => puedeMover(x, tipo));
  form.value = { tipo, monto: 0, concepto: "", moneda: "USD", cotizacion: null, cuentaCajaId: usaCuentasCaja.value ? cajaPorDefecto(disponibles) : null };
  error.value = "";
  show.value = true;
}

function onCuentaChange() {
  if (requiereCotizacion(cuentaForm.value)) { if (!form.value.cotizacion) form.value.cotizacion = blueVenta.value; }
  else form.value.cotizacion = null;
}

async function save() {
  if (usaCuentasCaja.value && !cuentaForm.value) { error.value = "Elegí la caja."; return; }
  if (usaCuentasCaja.value && !puedeMover(cuentaForm.value, form.value.tipo)) { error.value = motivoBancoBloqueado(form.value.tipo); return; }
  const currencyError = validarCotizacion(monedaForm.value, form.value.cotizacion);
  if (currencyError) { error.value = currencyError; return; }
  if (saving.value) return;
  saving.value = true;
  try {
    const { cuentaCajaId, moneda, ...rest } = form.value;
    await http.post("/caja/movimientos", usaCuentasCaja.value
      ? { ...rest, cuentaCajaId, cotizacion: monedaForm.value === "ARS" ? rest.cotizacion : null }
      : { ...rest, moneda });
    show.value = false;
    await load();
  } catch (e: any) {
    error.value = apiErrorMessage(e, "No se pudo registrar el movimiento.");
  } finally {
    saving.value = false;
  }
}

// ── Transferencias entre cajas ───────────────────────────────────────────────
const showTransfer = ref(false);
const transferError = ref("");
const transferSaving = ref(false);
const transfer = ref({ origenId: null as string | null, destinoId: null as string | null, importe: 0, cotizacion: null as number | null, observacion: "" });
const origen = computed(() => cuentas.value.find(x => x.id === transfer.value.origenId) ?? null);
const destino = computed(() => cuentas.value.find(x => x.id === transfer.value.destinoId) ?? null);
const transferUsaPesos = computed(() => origen.value?.moneda === "ARS" || destino.value?.moneda === "ARS");
const transferCalculo = computed(() => origen.value && destino.value
  ? calcularTransferencia(origen.value.moneda, destino.value.moneda, transfer.value.importe, transfer.value.cotizacion)
  : null);
const opcionesDestino = computed(() => opcionesOrigen.value.filter(x => x.id !== transfer.value.origenId));

function openTransfer() {
  transfer.value = { origenId: cajaPorDefecto(cuentasActivas.value), destinoId: null, importe: 0, cotizacion: null, observacion: "" };
  transferError.value = "";
  showTransfer.value = true;
}

function onTransferCajaChange() {
  if (transfer.value.destinoId === transfer.value.origenId) transfer.value.destinoId = null;
  if (transferUsaPesos.value) { if (!transfer.value.cotizacion) transfer.value.cotizacion = blueVenta.value; }
  else transfer.value.cotizacion = null;
}

async function saveTransfer() {
  transferError.value = "";
  if (!origen.value || !destino.value) { transferError.value = "Elegí la caja de origen y la de destino."; return; }
  if (origen.value.id === destino.value.id) { transferError.value = "Elegí cajas de origen y destino distintas."; return; }
  if (!(transfer.value.importe > 0)) { transferError.value = "El importe debe ser mayor que cero."; return; }
  if (transferUsaPesos.value && !(transfer.value.cotizacion && transfer.value.cotizacion > 0)) {
    transferError.value = "Ingresá la cotización del dólar para transferir con pesos."; return;
  }
  if (!transfer.value.observacion.trim()) { transferError.value = "La observación es obligatoria."; return; }
  if (transferSaving.value) return;
  transferSaving.value = true;
  try {
    await http.post("/caja/transferencias", { ...transfer.value, cotizacion: transferUsaPesos.value ? transfer.value.cotizacion : null });
    showTransfer.value = false;
    await load();
  } catch (e: any) {
    transferError.value = apiErrorMessage(e, "No se pudo registrar la transferencia.");
  } finally {
    transferSaving.value = false;
  }
}

function openObservation(movement: any) {
  editingMovement.value = movement;
  observation.value = movement.concepto;
  observationError.value = "";
}

async function saveObservation() {
  if (!editingMovement.value) return;
  if (!observation.value.trim()) {
    observationError.value = "La observación es obligatoria.";
    return;
  }
  try {
    await http.put(`/caja/movimientos/${editingMovement.value.id}/observacion`, {
      observacion: observation.value,
    });
    editingMovement.value = null;
    await load();
  } catch (e: any) {
    observationError.value = apiErrorMessage(
      e,
      "No se pudo modificar la observación.",
    );
  }
}

function exportCsv() {
  const conCaja = usaCuentasCaja.value;
  downloadCsv(
    `caja-${new Date().toISOString().slice(0, 10)}.csv`,
    ["Fecha", "Tipo", ...(conCaja ? ["Caja"] : []), "Observación", "Usuario", "Monto USD", "Moneda", "Importe moneda", "Cotización"],
    data.value.movimientos.map((m: any) => [
      new Date(m.fecha).toLocaleString("es-AR"),
      m.tipo,
      ...(conCaja ? [m.cuentaNombre ?? ""] : []),
      m.concepto,
      m.usuario,
      m.tipo === "Retiro" ? -m.monto : m.monto,
      m.monedaCobro, m.importeMonedaCobro, m.cotizacionAplicada ?? "",
    ]),
  );
}

function closeObservation() {
  editingMovement.value = null;
}

onMounted(async () => {
  await Promise.all([load(), cargarCuentas()]);
  try { blueVenta.value = (await http.get('/cotizaciones/dolares')).data?.blue?.venta ?? null; } catch { blueVenta.value = null; }
});
</script>

<template>
  <section class="page compact-page">
    <div class="page-toolbar flex justify-content-between align-items-center flex-wrap gap-3">
      <p class="page-desc text-color-secondary m-0">Ingresos y retiros trazables.</p>
      <div class="flex gap-2 flex-wrap">
        <AppButton
          label="Exportar a CSV"
          icon="pi pi-download"
          severity="secondary"
          :disabled="!data.movimientos.length"
          @click="exportCsv"
        />
        <AppButton v-if="usaCuentasCaja" label="Transferir entre cajas" icon="pi pi-arrow-right-arrow-left" severity="secondary"
          :disabled="!hasActiveBranch || cuentasActivas.length < 2" :no-permission="!auth.can('caja', 'transferir')" @click="openTransfer" />
        <AppButton label="Ingresar dinero" icon="pi pi-plus" :disabled="!hasActiveBranch" :no-permission="!auth.can('caja', 'crear')" @click="openForm('Ingreso')" />
        <AppButton label="Retirar dinero" severity="danger" :disabled="!hasActiveBranch" :no-permission="!auth.can('caja', 'crear')" @click="openForm('Retiro')" />
      </div>
    </div>

    <Message v-if="!hasActiveBranch" severity="warn" class="mb-3" :closable="false">
      Elegí una sucursal activa antes de registrar movimientos de caja.
    </Message>

    <Message v-if="loadError" severity="error" class="mb-3" :closable="false">
      {{ loadError }}
      <AppButton label="Reintentar" size="small" severity="secondary" class="ml-2" @click="load" />
    </Message>

    <template v-else>
      <div v-if="usaCuentasCaja" class="summary-metrics caja-total-row">
        <article class="card metric">
          <small>Saldo (equivalente en USD)</small>
          <strong>{{ money(data.saldo) }}</strong>
          <em>Calculado desde el historial</em>
        </article>
      </div>
      <div v-if="usaCuentasCaja" class="summary-metrics caja-cuentas">
        <article v-for="cuenta in cuentas" :key="cuenta.id" class="card metric caja-cuenta" :class="{ inactiva: cuenta.activa === false }">
          <small class="caja-cuenta-nombre">{{ cuenta.nombre }}</small>
          <strong>{{ formatSaldo(cuenta.saldo ?? 0, cuenta.moneda) }}</strong>
          <span class="caja-cuenta-tags">
            <Tag :value="cuenta.moneda" severity="secondary" />
            <Tag v-if="cuenta.tipo === 'Banco'" value="Banco" severity="info" />
            <Tag v-if="cuenta.activa === false" value="Inactiva" severity="warn" />
          </span>
        </article>
      </div>
      <div v-else class="summary-metrics">
        <article class="card metric">
          <small>Saldo (equivalente en USD)</small>
          <strong>{{ money(data.saldo) }}</strong>
          <em>Calculado desde el historial</em>
        </article>
        <article class="card metric"><small>Dólares en caja</small><strong>{{ money(data.saldoUsd ?? 0) }}</strong></article>
        <article class="card metric"><small>Pesos en caja</small><strong>{{ moneyArs.format(data.saldoArs ?? 0) }}</strong></article>
      </div>

      <Message v-if="usaCuentasCaja && hayBanco" severity="info" class="mb-2" :closable="false">
        <template v-if="puedeIngresarBanco">
          Podés ingresar dinero en las cajas de banco; retirarlo a mano es solo del administrador.
        </template>
        <template v-else>
          Para ingresar dinero a mano en las cajas de banco hace falta el permiso correspondiente, y los retiros son solo del administrador.
        </template>
        Cualquier usuario puede transferir entre cajas y los cobros de ventas y cuotas pueden ir al banco.
      </Message>

      <div v-if="usaCuentasCaja" class="caja-filtro flex align-items-center gap-2 mb-2">
        <label for="filtroCaja" class="text-sm">Caja</label>
        <Select input-id="filtroCaja" v-model="filtroCuenta" :options="opcionesFiltro" option-label="etiqueta" option-value="id"
          size="small" class="caja-filtro-select" @change="load" />
      </div>

      <div class="table-panel">
        <DataTable
          :value="data.movimientos"
          :loading="loading"
          paginator
          :rows="TABLE_ROWS"
          :rows-per-page-options="TABLE_ROWS_OPTIONS"
          striped-rows
        >
          <template #empty>
            <div class="text-center py-5">
              <p class="font-bold mb-2">Caja sin movimientos</p>
              <p class="text-color-secondary mb-3">Registrá un ingreso o un retiro para empezar el historial.</p>
              <AppButton v-if="auth.can('caja', 'crear')" label="Ingresar dinero" icon="pi pi-plus" :disabled="!hasActiveBranch" @click="openForm('Ingreso')" />
            </div>
          </template>
          <Column header="Fecha">
            <template #body="{ data: m }">{{ new Date(m.fecha).toLocaleString("es-AR") }}</template>
          </Column>
          <Column header="Tipo">
            <template #body="{ data: m }">
              <Tag :value="m.esTransferencia ? 'Transferencia' : m.tipo"
                :severity="m.esTransferencia ? 'info' : m.tipo === 'Retiro' ? 'warn' : 'success'" />
            </template>
          </Column>
          <Column v-if="usaCuentasCaja" field="cuentaNombre" header="Caja" body-class="cell-wrap" />
          <Column field="concepto" header="Observación" body-class="cell-wrap" />
          <Column field="usuario" header="Usuario" />
          <Column field="monedaCobro" header="Moneda" />
          <Column header="Recibido/entregado" body-class="cell-num cell-wrap">
            <template #body="{ data: m }">
              <span v-if="m.monedaCobro === 'ARS'">{{ moneyArs.format(m.importeMonedaCobro) }} · cot. {{ Number(m.cotizacionAplicada).toLocaleString('es-AR') }}</span>
              <span v-else>{{ money(m.importeMonedaCobro) }}</span>
            </template>
          </Column>
          <Column header="Monto" body-class="cell-num">
            <template #body="{ data: m }">
              <b :class="{ negative: m.tipo === 'Retiro' }">
                {{ m.tipo === "Retiro" ? "− " : "+ " }}{{ money(m.monto) }}
              </b>
            </template>
          </Column>
          <Column header="Acciones" body-class="cell-actions">
            <template #body="{ data: m }">
              <AppButton v-if="auth.can('caja', 'editar')" label="Editar observación" size="small" severity="secondary" @click="openObservation(m)" />
            </template>
          </Column>
        </DataTable>
      </div>
    </template>

    <Dialog
      v-model:visible="show"
      modal
      :header="form.tipo === 'Ingreso' ? 'Ingresar dinero' : 'Retirar dinero'"
      :style="{ width: 'min(480px, 96vw)' }"
    >
      <form @submit.prevent="save">
        <p class="mt-0">
          Se registrará a nombre de <b>{{ auth.state.user?.nombre }}</b>.
        </p>
        <p>Sucursal: <b>{{ activeBranchName }}</b></p>
        <Message v-if="error" severity="error" class="mb-3" :closable="false">{{ error }}</Message>

        <div class="grid formgrid p-fluid">
          <div v-if="usaCuentasCaja" class="field col-12" :class="{ 'md:col-6': requiereCotizacion(cuentaForm) }">
            <label for="movimientoCaja">Caja</label>
            <Select input-id="movimientoCaja" v-model="form.cuentaCajaId" :options="opcionesMovimiento" option-label="etiqueta"
              option-value="id" option-disabled="bloqueada" @change="onCuentaChange" />
            <small v-if="hayBancoBloqueado" class="text-color-secondary">{{ motivoBancoBloqueado(form.tipo) }}</small>
          </div>
          <div v-else class="field col-12 md:col-6">
            <label>Moneda</label>
            <Select v-model="form.moneda" :options="currencyOptions" option-label="label" option-value="value"
              @change="() => { if (form.moneda === 'ARS' && !form.cotizacion) form.cotizacion = blueVenta; if (form.moneda === 'USD') form.cotizacion = null }" />
          </div>
          <div v-if="monedaForm === 'ARS'" class="field col-12 md:col-6">
            <label>Cotización (ARS por USD)</label>
            <InputNumber v-model="form.cotizacion" :min="0.0001" :min-fraction-digits="2" :max-fraction-digits="4" required />
          </div>
          <div class="field col-12">
            <label>Monto ({{ monedaForm }})</label>
            <InputNumber
              v-model="form.monto"
              :min="0.01"
              :min-fraction-digits="2"
              :max-fraction-digits="2"
              mode="currency"
              :currency="monedaForm"
              locale="es-AR"
              required
            />
            <small v-if="monedaForm === 'ARS' && equivalentUsd !== null" class="text-color-secondary">Equivale a {{ money(equivalentUsd) }}</small>
          </div>
          <div class="field col-12">
            <label>Observación / motivo</label>
            <Textarea
              v-model="form.concepto"
              maxlength="500"
              rows="4"
              placeholder="Ej.: compra de insumos, aporte de capital..."
              required
              auto-resize
            />
          </div>
        </div>

        <div class="flex justify-content-end gap-2 mt-4">
          <AppButton type="button" label="Cancelar" severity="secondary" @click="show = false" />
          <AppButton
            type="submit"
            :label="`Confirmar ${form.tipo.toLowerCase()}`"
            :severity="form.tipo === 'Retiro' ? 'danger' : undefined"
            :loading="saving"
            :disabled="saving"
          />
        </div>
      </form>
    </Dialog>

    <Dialog v-model:visible="showTransfer" modal header="Transferir entre cajas" :style="{ width: 'min(520px, 96vw)' }">
      <form @submit.prevent="saveTransfer">
        <p class="mt-0">Sale de una caja y entra en otra: el saldo total no cambia.</p>
        <Message v-if="transferError" severity="error" class="mb-3" :closable="false">{{ transferError }}</Message>
        <div class="grid formgrid p-fluid">
          <div class="field col-12 md:col-6">
            <label for="transferOrigen">Desde</label>
            <Select input-id="transferOrigen" v-model="transfer.origenId" :options="opcionesOrigen" option-label="etiqueta"
              option-value="id" @change="onTransferCajaChange" />
            <small v-if="origen" class="text-color-secondary">Saldo: {{ formatSaldo(origen.saldo ?? 0, origen.moneda) }}</small>
          </div>
          <div class="field col-12 md:col-6">
            <label for="transferDestino">Hacia</label>
            <Select input-id="transferDestino" v-model="transfer.destinoId" :options="opcionesDestino" option-label="etiqueta"
              option-value="id" placeholder="Elegí la caja" @change="onTransferCajaChange" />
          </div>
          <div class="field col-12" :class="{ 'md:col-6': transferUsaPesos }">
            <label for="transferImporte">Importe ({{ origen?.moneda ?? 'USD' }})</label>
            <InputNumber input-id="transferImporte" v-model="transfer.importe" :min="0.01" :min-fraction-digits="2" :max-fraction-digits="2"
              mode="currency" :currency="origen?.moneda ?? 'USD'" locale="es-AR" required />
          </div>
          <div v-if="transferUsaPesos" class="field col-12 md:col-6">
            <label for="transferCotizacion">Cotización (ARS por USD)</label>
            <InputNumber input-id="transferCotizacion" v-model="transfer.cotizacion" :min="0.0001" :min-fraction-digits="2" :max-fraction-digits="4" required />
          </div>
          <div v-if="destino && transferCalculo && transfer.importe > 0" class="col-12 mb-2">
            <Message severity="secondary" :closable="false">
              Se acreditan <b>{{ formatSaldo(transferCalculo.acreditado, destino.moneda) }}</b> en {{ destino.nombre }}
              <template v-if="transferUsaPesos"> (equivale a {{ formatSaldo(transferCalculo.montoUsd, "USD") }})</template>.
            </Message>
          </div>
          <div class="field col-12">
            <label for="transferObs">Observación / motivo</label>
            <Textarea id="transferObs" v-model="transfer.observacion" maxlength="500" rows="3" placeholder="Ej.: depósito del efectivo en el banco" required auto-resize />
          </div>
        </div>
        <div class="flex justify-content-end gap-2 mt-3">
          <AppButton type="button" label="Cancelar" severity="secondary" @click="showTransfer = false" />
          <AppButton type="submit" label="Confirmar transferencia" :loading="transferSaving" :disabled="transferSaving" />
        </div>
      </form>
    </Dialog>

    <Dialog
      :visible="editingMovement !== null"
      modal
      header="Editar observación"
      :style="{ width: 'min(480px, 96vw)' }"
      @update:visible="(v) => { if (!v) closeObservation() }"
    >
      <form v-if="editingMovement" @submit.prevent="saveObservation">
        <p class="mt-0">
          {{ new Date(editingMovement.fecha).toLocaleString("es-AR") }} ·
          <b>{{ editingMovement.tipo }}</b> · {{ money(editingMovement.monto) }}
        </p>
        <Message v-if="observationError" severity="error" class="mb-3" :closable="false">{{ observationError }}</Message>

        <div class="field">
          <label>Observación / motivo</label>
          <Textarea v-model="observation" maxlength="500" rows="4" required auto-resize />
          <small class="text-color-secondary">
            El tipo y el monto del movimiento no se modificarán.<template v-if="editingMovement.esTransferencia"> En una transferencia se edita solo esta pata.</template>
          </small>
        </div>

        <div class="flex justify-content-end gap-2 mt-4">
          <AppButton type="button" label="Cancelar" severity="secondary" @click="closeObservation" />
          <AppButton type="submit" label="Guardar observación" />
        </div>
      </form>
    </Dialog>
  </section>
</template>

<style scoped>
.caja-total-row {
  grid-template-columns: 1fr;
}
.caja-cuentas {
  grid-template-columns: repeat(auto-fit, minmax(190px, 1fr));
}
.caja-cuentas strong {
  font-size: 1.1rem !important;
  overflow-wrap: anywhere;
}
.caja-cuenta-nombre {
  overflow-wrap: anywhere;
}
.caja-cuenta-tags {
  display: flex;
  justify-content: center;
  flex-wrap: wrap;
  gap: 0.25rem;
  margin-top: 0.35rem;
}
.caja-cuenta.inactiva {
  opacity: 0.75;
}
.caja-filtro-select {
  width: min(22rem, 100%);
}
@media (max-width: 480px) {
  .caja-cuentas {
    grid-template-columns: 1fr 1fr;
  }
}
</style>
