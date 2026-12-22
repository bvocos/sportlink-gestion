using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Api.Features.Auth;

[JsonConverter(typeof(PermisosMatrizJsonConverter))]
public sealed class PermisosMatriz
{
    public Dictionary<string, Dictionary<string, bool>> Modulos { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, bool> Montos { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Puede(string modulo, string accion) =>
        Modulos.TryGetValue(modulo, out var acciones) &&
        acciones.TryGetValue(accion, out var permitido) && permitido;

    public bool PuedeVerMontos(string modulo) => Montos.TryGetValue(modulo, out var permitido) && permitido;

    public IEnumerable<string> PermisosActivos()
    {
        foreach (var (modulo, acciones) in Modulos)
            foreach (var (accion, permitido) in acciones)
                if (permitido) yield return $"{modulo}.{accion}";
        foreach (var (modulo, permitido) in Montos)
            if (permitido) yield return $"{modulo}.verMontos";
    }

    public Dictionary<string, string[]> Validar()
    {
        var errors = new Dictionary<string, string[]>();
        foreach (var (modulo, acciones) in Modulos)
        {
            if (!Permissions.Catalogo.TryGetValue(modulo, out var validas))
            {
                errors[$"permisos.{modulo}"] = ["El módulo no existe en el catálogo de permisos."];
                continue;
            }
            var invalidas = acciones.Keys.Where(x => !validas.Contains(x, StringComparer.OrdinalIgnoreCase)).ToArray();
            if (invalidas.Length > 0)
                errors[$"permisos.{modulo}"] = [$"Acciones inválidas: {string.Join(", ", invalidas)}."];
        }
        foreach (var modulo in Montos.Keys.Where(x => !Permissions.ModulosConMontos.Contains(x, StringComparer.OrdinalIgnoreCase)))
            errors[$"permisos.{modulo}.verMontos"] = ["Este módulo no admite el permiso verMontos."];
        return errors;
    }

    public static PermisosMatriz Todos()
    {
        var result = new PermisosMatriz();
        foreach (var (modulo, acciones) in Permissions.Catalogo)
            result.Modulos[modulo] = acciones.ToDictionary(x => x, _ => true, StringComparer.OrdinalIgnoreCase);
        foreach (var modulo in Permissions.ModulosConMontos) result.Montos[modulo] = true;
        return result;
    }

    /// <summary>
    /// Formato legacy (array de módulos): se convierte con el catálogo histórico, se heredan las acciones separadas
    /// después (por ejemplo pedidos desde stock) y se descartan las claves que ya no existen.
    /// </summary>
    public static PermisosMatriz DesdeModulosLegacy(IEnumerable<string> modulos)
    {
        var legacy = PermisosCatalogMigration.ConvertirLegacy(modulos).ToJsonString();
        var json = PermisosCatalogMigration.Migrar(legacy, out _) ?? legacy;
        var completa = JsonSerializer.Deserialize<PermisosMatriz>(json) ?? new();
        var result = new PermisosMatriz();
        foreach (var (modulo, acciones) in completa.Modulos)
            if (Permissions.Catalogo.TryGetValue(modulo, out var validas))
                result.Modulos[modulo] = acciones.Where(x => validas.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
                    .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (modulo, valor) in completa.Montos)
            if (Permissions.ModulosConMontos.Contains(modulo, StringComparer.OrdinalIgnoreCase)) result.Montos[modulo] = valor;
        return result;
    }

    public static PermisosMatriz DesdeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
                return DesdeModulosLegacy(document.RootElement.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
            return JsonSerializer.Deserialize<PermisosMatriz>(json) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public static Dictionary<string, object> ToDictionary(PermisosMatriz permisos)
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var (modulo, acciones) in permisos.Modulos)
            result[modulo] = acciones;
        foreach (var (modulo, permitido) in permisos.Montos)
            result[$"{modulo}.verMontos"] = permitido;
        return result;
    }

    public static PermisosMatriz DesdeClaims(ClaimsPrincipal user)
    {
        if (user.IsInRole("Administrador")) return Todos();
        var result = new PermisosMatriz();
        foreach (var value in user.FindAll("permiso").Select(x => x.Value))
        {
            var separator = value.IndexOf('.');
            if (separator <= 0) continue;
            var modulo = value[..separator];
            var accion = value[(separator + 1)..];
            if (accion.Equals("verMontos", StringComparison.OrdinalIgnoreCase)) result.Montos[modulo] = true;
            else
            {
                if (!result.Modulos.TryGetValue(modulo, out var acciones)) result.Modulos[modulo] = acciones = new(StringComparer.OrdinalIgnoreCase);
                acciones[accion] = true;
            }
        }
        return result;
    }
}

public sealed class PermisosMatrizJsonConverter : JsonConverter<PermisosMatriz>
{
    public override PermisosMatriz Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind == JsonValueKind.Array)
            return PermisosMatriz.DesdeModulosLegacy(document.RootElement.EnumerateArray().Select(x => x.GetString() ?? ""));
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("La matriz de permisos debe ser un objeto.");
        var result = new PermisosMatriz();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Name.EndsWith(".verMontos", StringComparison.OrdinalIgnoreCase))
            {
                result.Montos[property.Name[..^".verMontos".Length]] = property.Value.ValueKind == JsonValueKind.True;
                continue;
            }
            if (property.Value.ValueKind != JsonValueKind.Object) throw new JsonException($"El permiso {property.Name} debe contener acciones.");
            result.Modulos[property.Name] = property.Value.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.ValueKind == JsonValueKind.True, StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }

    public override void Write(Utf8JsonWriter writer, PermisosMatriz value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (modulo, acciones) in value.Modulos.OrderBy(x => x.Key))
        {
            writer.WritePropertyName(modulo); writer.WriteStartObject();
            foreach (var (accion, permitido) in acciones) writer.WriteBoolean(accion, permitido);
            writer.WriteEndObject();
        }
        foreach (var (modulo, permitido) in value.Montos.OrderBy(x => x.Key)) writer.WriteBoolean($"{modulo}.verMontos", permitido);
        writer.WriteEndObject();
    }
}

/// <summary>Acción de un módulo. <c>Requiere</c> y <c>HeredaDe</c> usan el formato "modulo.accion".</summary>
public sealed record AccionPermiso(
    string Clave, string Etiqueta, string Descripcion, IReadOnlyList<string> Requiere,
    string? HeredaDe = null, bool Sensible = false, string? RequiereFlagSucursal = null);

/// <summary>Módulo del catálogo. <c>RequiereFlagSucursal</c>: una de <see cref="Permissions.FlagsSucursal"/>.</summary>
public sealed record ModuloPermiso(
    string Clave, string Etiqueta, string Descripcion, string Grupo, int Orden, string? RequiereFlagSucursal,
    IReadOnlyList<AccionPermiso> Acciones);

public sealed record PerfilPermisos(string Clave, string Nombre, string Descripcion, IReadOnlyList<string> Permisos);

/// <summary>
/// Catálogo de permisos asignables por usuario: única fuente de verdad del backend y de la pantalla de Usuarios.
/// Usuarios, Sucursales, Auditoría y el ABM de cajas no están acá:
/// son solo del rol Administrador.
/// </summary>
public static class Permissions
{
    public const string VerMontos = "verMontos";
    public const string FlagImportaciones = "usaImportaciones";
    public const string FlagPedidos = "usaPedidos";
    public const string FlagSeguimientoPresupuestos = "usaSeguimientoPresupuestos";
    public const string FlagCuentasCaja = "usaCuentasCaja";
    public const string FlagContabilidad = "usaContabilidad";
    /// <summary>Banderas de sucursal válidas para <c>RequiereFlagSucursal</c> (módulos y acciones).</summary>
    public static readonly IReadOnlyList<string> FlagsSucursal = [FlagImportaciones, FlagPedidos, FlagSeguimientoPresupuestos, FlagCuentasCaja, FlagContabilidad];

    private static AccionPermiso Ver(string descripcion, string? heredaDe = null) =>
        new("ver", "Acceso al módulo", descripcion, [], heredaDe);

    private static AccionPermiso Accion(string modulo, string clave, string etiqueta, string descripcion,
        string? heredaDe = null, bool sensible = false, string? flag = null, string[]? requiere = null) =>
        new(clave, etiqueta, descripcion, new[] { $"{modulo}.ver" }.Concat(requiere ?? []).Distinct().ToArray(), heredaDe, sensible, flag);

    private static AccionPermiso Montos(string modulo, string descripcion) =>
        Accion(modulo, VerMontos, "Ver importes", descripcion, sensible: true);

    public static readonly IReadOnlyList<ModuloPermiso> Modulos =
    [
        // ── Comercial ───────────────────────────────────────────────────────────
        new("dashboard", "Inicio", "Tablero con los indicadores del mes.", "Comercial", 10, null,
            [Ver("Ver el tablero de inicio.")]),
        new("ventas", "Ventas", "Ventas, remitos, cobros de saldo y seguimiento de cada operación.", "Comercial", 20, null,
        [
            Ver("Ver el listado y el detalle de las ventas."),
            Accion("ventas", "crear", "Crear ventas", "Cargar ventas nuevas y emitir remitos."),
            Accion("ventas", "editar", "Editar ventas y habilitar seguimiento de saldo", "Modificar ventas existentes y activar el seguimiento del saldo."),
            Accion("ventas", "entregar", "Marcar entregas", "Marcar una venta como entregada y revertir la entrega.", heredaDe: "ventas.editar"),
            Accion("ventas", "cancelar", "Cancelar ventas", "Cancelar una venta (devuelve el stock).", heredaDe: "ventas.editar", sensible: true),
            Accion("ventas", "eliminar", "Eliminar ventas", "Borrar ventas.", sensible: true),
            Montos("ventas", "Ver precios, totales y saldos de las ventas y de la cuenta corriente.")
        ]),
        new("stock", "Stock", "Disponibilidad por depósito, ingresos, ajustes e historial de movimientos.", "Comercial", 30, null,
        [
            Ver("Ver el stock disponible y el historial de movimientos."),
            Accion("stock", "crear", "Registrar ingresos", "Cargar ingresos de mercadería y rollos."),
            Accion("stock", "editar", "Ajustar y reasignar stock", "Hacer ajustes manuales y reasignar stock entre importaciones o variantes.", sensible: true)
        ]),
        new("importaciones", "Importaciones", "Importaciones y recepción de la mercadería importada.", "Comercial", 40, FlagImportaciones,
        [
            Ver("Ver las importaciones, sus saldos y sus ventas.", heredaDe: "stock.ver"),
            Accion("importaciones", "crear", "Crear importaciones y recibir mercadería", "Dar de alta importaciones y registrar su recepción.", heredaDe: "stock.crear", requiere: ["stock.ver"]),
            Accion("importaciones", "editar", "Editar importaciones", "Modificar los datos de una importación.", heredaDe: "stock.editar", requiere: ["stock.ver"]),
            Accion("importaciones", "eliminar", "Eliminar importaciones", "Borrar importaciones.", heredaDe: "stock.eliminar", sensible: true, requiere: ["stock.ver"])
        ]),
        new("pedidos", "Pedidos", "Pedidos de mercadería al proveedor y su recepción.", "Comercial", 50, FlagPedidos,
        [
            Ver("Ver los pedidos, su detalle y el PDF.", heredaDe: "stock.ver"),
            Accion("pedidos", "crear", "Crear pedidos", "Armar pedidos nuevos.", heredaDe: "stock.crear", requiere: ["stock.ver"]),
            Accion("pedidos", "editar", "Editar, enviar y reabrir pedidos", "Modificar pedidos y cambiar su estado a enviado o abierto.", heredaDe: "stock.editar", requiere: ["stock.ver"]),
            Accion("pedidos", "recibir", "Recibir mercadería", "Registrar la recepción de un pedido (ingresa stock).", heredaDe: "stock.crear", requiere: ["stock.ver"]),
            Accion("pedidos", "cancelar", "Cancelar pedidos", "Cancelar un pedido abierto o enviado.", heredaDe: "stock.editar", sensible: true, requiere: ["stock.ver"]),
            Accion("pedidos", "eliminar", "Eliminar pedidos", "Borrar pedidos que nunca se enviaron.", heredaDe: "stock.eliminar", sensible: true, requiere: ["stock.ver"])
        ]),
        new("presupuestos", "Presupuestos", "Presupuestos para clientes y su PDF.", "Comercial", 60, null,
        [
            Ver("Ver los presupuestos y descargar el PDF."),
            Accion("presupuestos", "crear", "Crear presupuestos", "Armar presupuestos nuevos."),
            Accion("presupuestos", "editar", "Editar presupuestos", "Modificar presupuestos existentes."),
            Accion("presupuestos", "eliminar", "Eliminar presupuestos", "Borrar presupuestos.", sensible: true),
            Accion("presupuestos", "seguimiento", "Seguimiento de presupuestos",
                "Ver los recontactos pendientes a los 7 y 20 días y registrar el resultado de cada contacto",
                heredaDe: "presupuestos.editar", flag: FlagSeguimientoPresupuestos)
        ]),
        new("entregas", "Entregas", "Agenda de las próximas entregas.", "Comercial", 70, null,
            [Ver("Ver las próximas entregas. Para marcarlas como entregadas hace falta Ventas → Marcar entregas.")]),
        new("clientes", "Clientes", "Clientes y sus datos fiscales.", "Comercial", 80, null,
        [
            Ver("Ver los clientes. La cuenta corriente y los deudores además requieren Ventas → Acceso al módulo."),
            Accion("clientes", "crear", "Crear clientes", "Dar de alta clientes."),
            Accion("clientes", "editar", "Editar clientes", "Modificar los datos de un cliente."),
            Accion("clientes", "eliminar", "Eliminar clientes", "Borrar clientes.", sensible: true)
        ]),
        new("cuotas", "Cuotas", "Cuotas pendientes y abonadas, pagos y recibos.", "Comercial", 90, null,
        [
            Ver("Ver las cuotas y descargar recibos."),
            Accion("cuotas", "editar", "Cambiar vencimientos", "Modificar la fecha de vencimiento de una cuota."),
            Accion("cuotas", "registrarPago", "Registrar pagos", "Cobrar cuotas y saldos de ventas.", requiere: ["ventas.ver"]),
            Accion("cuotas", "anularPago", "Anular pagos", "Anular el cobro de una cuota o de un saldo.", sensible: true, requiere: ["ventas.ver"]),
            Montos("cuotas", "Ver los importes de las cuotas y el total pendiente.")
        ]),
        // ── Finanzas ────────────────────────────────────────────────────────────
        new("caja", "Caja", "Saldos y movimientos de caja.", "Finanzas", 110, null,
        [
            Ver("Ver los saldos y los movimientos de caja."),
            Accion("caja", "crear", "Ingresos y retiros manuales",
                "Registrar ingresos y retiros manuales en cajas de efectivo. En cajas Banco hace falta el permiso de abajo."),
            Accion("caja", "moverBanco", "Ingresar y retirar dinero en cajas Banco",
                "Registrar ingresos y retiros manuales en las cajas Banco.",
                heredaDe: "caja.crear", sensible: true, flag: FlagCuentasCaja, requiere: ["caja.crear"]),
            Accion("caja", "editar", "Editar observaciones de movimientos", "Corregir la observación de un movimiento."),
            Accion("caja", "transferir", "Transferir entre cajas", "Mover dinero entre las cajas de la sucursal.", heredaDe: "caja.crear", flag: FlagCuentasCaja)
        ]),
        new("gastos", "Gastos", "Gastos de la sucursal.", "Finanzas", 120, null,
        [
            Ver("Ver los gastos."),
            Accion("gastos", "crear", "Crear gastos", "Registrar gastos nuevos."),
            Accion("gastos", "editar", "Editar gastos", "Modificar gastos existentes."),
            Accion("gastos", "eliminar", "Eliminar gastos", "Borrar gastos.", sensible: true)
        ]),
        new("rentabilidad", "Rentabilidad", "Reporte de rentabilidad por venta.", "Finanzas", 130, null,
            [Ver("Ver y exportar el reporte de rentabilidad.")]),
        new("contabilidad", "Contabilidad", "Partidas previstas, flujo diario de fondos por moneda y conciliación con Caja.", "Finanzas", 140, FlagContabilidad,
        [
            Ver("Ver el flujo diario, las partidas, las fórmulas y los enlaces."),
            Accion("contabilidad", "crear", "Crear partidas", "Cargar ingresos y egresos previstos."),
            Accion("contabilidad", "editar", "Editar y anular partidas", "Modificar partidas pendientes y anularlas."),
            Accion("contabilidad", "eliminar", "Eliminar partidas", "Borrar partidas que no estén realizadas.", sensible: true),
            Accion("contabilidad", "conciliar", "Conciliar con Caja", "Vincular una partida con su movimiento real de Caja y deshacer la vinculación."),
            Accion("contabilidad", "exportar", "Exportar partidas", "Descargar las partidas en CSV."),
            Accion("contabilidad", "configurar", "Configurar mínimos de caja", "Definir el saldo mínimo de caja en pesos y en dólares.", sensible: true),
            Accion("contabilidad", "importar", "Importar la planilla de flujo de fondos",
                "Analizar e importar la planilla de flujo de fondos y deshacer la importación. Solo donde el importador está habilitado.",
                sensible: true, flag: FlagContabilidad)
        ]),
        // ── Sistema ─────────────────────────────────────────────────────────────
        new("administracion", "Productos", "Productos (tipos de césped), precios y colores.", "Sistema", 210, null,
        [
            Ver("Ver los productos."),
            Accion("administracion", "crear", "Crear productos", "Dar de alta productos."),
            Accion("administracion", "editar", "Editar productos", "Modificar productos, precios y colores."),
            Accion("administracion", "eliminar", "Eliminar productos", "Borrar productos.", heredaDe: "administracion.editar", sensible: true)
        ])
    ];

    public static readonly IReadOnlyList<string> Grupos = ["Comercial", "Finanzas", "Sistema"];

    /// <summary>Acciones de cada módulo (sin verMontos, que se guarda como clave plana "modulo.verMontos").</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Catalogo = Modulos.ToDictionary(
        m => m.Clave, m => m.Acciones.Where(a => a.Clave != VerMontos).Select(a => a.Clave).ToArray(), StringComparer.OrdinalIgnoreCase);
    public static readonly string[] ModulosConMontos = Modulos.Where(m => m.Acciones.Any(a => a.Clave == VerMontos)).Select(m => m.Clave).ToArray();
    public static IEnumerable<string> All => Catalogo.Keys;

    public static IEnumerable<(ModuloPermiso Modulo, AccionPermiso Accion)> TodasLasAcciones() =>
        Modulos.SelectMany(m => m.Acciones.Select(a => (m, a)));

    public static AccionPermiso? Buscar(string clave)
    {
        var separador = clave.IndexOf('.');
        if (separador <= 0) return null;
        var modulo = Modulos.FirstOrDefault(m => m.Clave.Equals(clave[..separador], StringComparison.OrdinalIgnoreCase));
        return modulo?.Acciones.FirstOrDefault(a => a.Clave.Equals(clave[(separador + 1)..], StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Agrega a la lista todas las acciones requeridas, en cascada.</summary>
    public static IReadOnlyList<string> ConDependencias(IEnumerable<string> permisos)
    {
        var resultado = new List<string>();
        var pendientes = new Queue<string>(permisos);
        while (pendientes.Count > 0)
        {
            var clave = pendientes.Dequeue();
            if (resultado.Contains(clave, StringComparer.OrdinalIgnoreCase)) continue;
            resultado.Add(clave);
            foreach (var requerida in Buscar(clave)?.Requiere ?? []) pendientes.Enqueue(requerida);
        }
        return resultado;
    }

    // Bruno puede ajustar estos perfiles: son puntos de partida editables en la pantalla de Usuarios, no roles fijos.
    // Al aplicarlos se completan las dependencias (Requiere) y se omiten los módulos que la sucursal no usa.
    private static readonly string[] Vendedor =
    [
        "dashboard.ver", "ventas.ver", "ventas.crear", "ventas.editar", "ventas.entregar", "ventas.verMontos", "entregas.ver",
        "presupuestos.ver", "presupuestos.crear", "presupuestos.editar", "presupuestos.seguimiento", "clientes.ver", "clientes.crear", "clientes.editar",
        "cuotas.ver", "stock.ver"
    ];

    public static readonly IReadOnlyList<PerfilPermisos> Perfiles =
    [
        new("soloLectura", "Solo lectura", "Puede consultar casi todo, sin modificar nada ni ver caja, gastos, rentabilidad ni importes.",
            ConDependencias(["dashboard.ver", "ventas.ver", "entregas.ver", "presupuestos.ver", "clientes.ver", "cuotas.ver", "stock.ver",
                "importaciones.ver", "pedidos.ver", "administracion.ver"])),
        new("vendedor", "Vendedor", "Vende, entrega, presupuesta y atiende clientes. Ve importes de ventas.", ConDependencias(Vendedor)),
        new("administrativo", "Administrativo", "Lo del vendedor más cobranzas, caja, gastos, ingresos de stock, importaciones y pedidos. Sin eliminar.",
            ConDependencias(Vendedor.Concat([
                "ventas.cancelar", "cuotas.editar", "cuotas.registrarPago", "cuotas.anularPago", "cuotas.verMontos",
                "caja.ver", "caja.crear", "caja.moverBanco", "caja.editar", "caja.transferir", "gastos.ver", "gastos.crear", "gastos.editar",
                "stock.crear", "importaciones.ver", "importaciones.crear", "pedidos.ver", "pedidos.crear", "pedidos.editar", "pedidos.recibir",
                "administracion.ver"]))),
        new("sinAccesos", "Sin accesos", "Quita todos los permisos.", [])
    ];
}

public sealed record PermisoRequirement(string Modulo, string Accion) : IAuthorizationRequirement;

public sealed class PermisoHandler : AuthorizationHandler<PermisoRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermisoRequirement requirement)
    {
        if (context.User.IsInRole("Administrador") || context.User.HasClaim("permiso", $"{requirement.Modulo}.{requirement.Accion}"))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

public sealed class PermisoPolicyProvider(IOptions<AuthorizationOptions> options) : DefaultAuthorizationPolicyProvider(options)
{
    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        var configured = await base.GetPolicyAsync(policyName);
        if (configured is not null) return configured;
        if (Permissions.Catalogo.ContainsKey(policyName))
            return new AuthorizationPolicyBuilder().AddRequirements(new PermisoRequirement(policyName, "ver")).Build();
        return null;
    }
}

public static class PermisoEndpointExtensions
{
    public static RouteHandlerBuilder RequirePermiso(this RouteHandlerBuilder builder, string modulo, string accion)
    {
        if (!Permissions.Catalogo.TryGetValue(modulo, out var acciones) || !acciones.Contains(accion, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Permiso inválido: {modulo}.{accion}");
        return builder.RequireAuthorization(policy => policy.AddRequirements(new PermisoRequirement(modulo, accion)));
    }
}
