namespace Acusa.Orquestador.PacPruebas;

public sealed record RegistroPacPruebas(long RecursoId, string Empresa, string UuidOrigen, string? IdPac, string? UuidPac, string Estado, string? Detalle, string Actualizado);

public sealed class EspejoPacPruebas(Opciones opciones, Almacen almacen, IHttpClientFactory fabrica, ILogger<EspejoPacPruebas> bitacora)
{
    public const string NombreCliente = "pac-pruebas";
    public const string Proveedor = "Facturama (sandbox)";
    public const string EstadoTimbrada = "timbrada";
    public const string EstadoCancelada = "cancelada";
    public const string EstadoCancelacionPendiente = "cancelacion-pendiente";
    public const string EstadoError = "error";

    public bool Activo(string empresa)
    {
        if (string.IsNullOrWhiteSpace(opciones.PacPruebasUsuario) || string.IsNullOrWhiteSpace(opciones.PacPruebasClave))
        {
            return false;
        }

        var empresas = opciones.PacPruebasEmpresas.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return empresas.Contains(empresa, StringComparer.OrdinalIgnoreCase);
    }

    public object Datos(RegistroPacPruebas registro) => new
    {
        proveedor = Proveedor,
        portal = opciones.PacPruebasPortal,
        estado = registro.Estado,
        id = registro.IdPac,
        uuid = registro.UuidPac,
        detalle = registro.Detalle,
        actualizado = registro.Actualizado,
    };

    public async Task<RegistroPacPruebas?> TimbrarAsync(string clienteId, string empresa, long recursoId, string uuidOrigen, string? xml, CancellationToken cancelacion)
    {
        if (!Activo(empresa))
        {
            return null;
        }

        var anterior = almacen.PacPruebasDelRecurso(clienteId, recursoId);
        if (anterior is { UuidPac: not null } && string.Equals(anterior.UuidOrigen, uuidOrigen, StringComparison.OrdinalIgnoreCase))
        {
            return anterior;
        }

        if (string.IsNullOrWhiteSpace(xml))
        {
            return Guardar(clienteId, new RegistroPacPruebas(recursoId, empresa, uuidOrigen, null, null, EstadoError, "Comercial no entregó el XML; el documento no se repitió en el PAC de pruebas.", Ahora()));
        }

        var traduccion = CfdiParaFacturama.Traducir(xml, uuid => almacen.UuidEnPacPruebas(clienteId, uuid));
        if (traduccion.Cuerpo is null)
        {
            return Guardar(clienteId, new RegistroPacPruebas(recursoId, empresa, uuidOrigen, null, null, EstadoError, traduccion.Problema, Ahora()));
        }

        var respuesta = await LlamarAsync(cliente => cliente.TimbrarAsync(traduccion.Cuerpo, cancelacion));
        if (!respuesta.Ok)
        {
            return Guardar(clienteId, new RegistroPacPruebas(recursoId, empresa, uuidOrigen, null, null, EstadoError, respuesta.Problema, Ahora()));
        }

        return Guardar(clienteId, new RegistroPacPruebas(recursoId, empresa, uuidOrigen, respuesta.Id, respuesta.Uuid, EstadoTimbrada, null, Ahora()));
    }

    public async Task<RegistroPacPruebas?> CancelarAsync(string clienteId, string empresa, long recursoId, string motivo, string? uuidSustitutoOrigen, CancellationToken cancelacion)
    {
        if (!Activo(empresa))
        {
            return null;
        }

        var registro = almacen.PacPruebasDelRecurso(clienteId, recursoId);
        if (registro?.IdPac is null)
        {
            return new RegistroPacPruebas(recursoId, empresa, string.Empty, null, null, EstadoError, "El documento no se timbró en el PAC de pruebas, así que ahí no hay nada que cancelar.", Ahora());
        }

        string? uuidSustitutoPac = null;
        if (motivo == "01")
        {
            uuidSustitutoPac = almacen.UuidEnPacPruebas(clienteId, uuidSustitutoOrigen ?? string.Empty);
            if (uuidSustitutoPac is null)
            {
                return Guardar(clienteId, registro with { Detalle = "El CFDI sustituto no está timbrado en el PAC de pruebas; no se canceló ahí.", Actualizado = Ahora() });
            }
        }

        var respuesta = await LlamarAsync(cliente => cliente.CancelarAsync(registro.IdPac, motivo, uuidSustitutoPac, cancelacion));
        if (!respuesta.Ok)
        {
            return Guardar(clienteId, registro with { Detalle = respuesta.Problema, Actualizado = Ahora() });
        }

        var estado = EstadoCancelada;
        if (respuesta.Estado == "pending")
        {
            estado = EstadoCancelacionPendiente;
        }

        return Guardar(clienteId, registro with { Estado = estado, Detalle = null, Actualizado = Ahora() });
    }

    private async Task<RespuestaFacturama> LlamarAsync(Func<ClienteFacturama, Task<RespuestaFacturama>> llamada)
    {
        var http = fabrica.CreateClient(NombreCliente);
        var cliente = new ClienteFacturama(http, opciones.PacPruebasUsuario, opciones.PacPruebasClave);
        try
        {
            return await llamada(cliente);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            bitacora.LogWarning(error, "No se pudo llamar al PAC de pruebas.");
            return new RespuestaFacturama(false, null, null, null, "No se pudo llamar al PAC de pruebas: " + error.Message);
        }
    }

    private RegistroPacPruebas Guardar(string clienteId, RegistroPacPruebas registro)
    {
        almacen.GuardarPacPruebas(clienteId, registro);
        return registro;
    }

    private static string Ahora() => DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
}
