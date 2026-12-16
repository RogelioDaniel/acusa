using System.Collections.Concurrent;
using System.Globalization;
using Acusa.Sdk.Application.Clientes;

namespace Acusa.Sdk.Application.Simulado;

/// <summary>Clientes en memoria con las mismas reglas observadas en CONTPAQi (lista de precios 1, tipo 1, moneda 1).</summary>
public sealed class ClienteGatewayEnMemoria(int listaPrecios = 1) : IClienteGateway
{
    private const int TipoProveedor = 3;

    private readonly ConcurrentDictionary<string, Cliente> _clientes = new(StringComparer.Ordinal);

    public Task<Cliente?> BuscarAsync(string codigo, CancellationToken ct) =>
        Task.FromResult(_clientes.TryGetValue(codigo, out var c) ? c : null);

    public Task<PaginaDeCatalogo<Cliente>> ListarAsync(int pagina, int porPagina, CancellationToken ct)
    {
        var clientes = _clientes.Values
            .Where(cliente => cliente.Tipo != TipoProveedor)
            .OrderBy(cliente => cliente.Codigo, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult(PaginaDeCatalogo<Cliente>.De(clientes, pagina, porPagina));
    }

    private readonly ConcurrentDictionary<int, Direccion> _direcciones = new();
    private readonly object _candadoDirecciones = new();
    private int _ultimaDireccion;

    public Task<Direccion?> BuscarDireccionAsync(string codigoCliente, int tipo, CancellationToken ct) =>
        Task.FromResult(DireccionesDelCliente(codigoCliente).FirstOrDefault(direccion => direccion.Tipo == tipo));

    public Task<ResultadoDireccion> GuardarDireccionAsync(Direccion direccion, CancellationToken ct)
    {
        if (!_clientes.ContainsKey(direccion.CodigoCliente))
        {
            return Task.FromResult(ClienteInexistente(direccion.CodigoCliente));
        }

        lock (_candadoDirecciones)
        {
            var actual = DireccionesDelCliente(direccion.CodigoCliente).FirstOrDefault(existente => existente.Tipo == direccion.Tipo);
            if (actual is null)
            {
                return Task.FromResult(Agregar(direccion));
            }

            return Task.FromResult(Reemplazar(Combinar(actual, direccion)));
        }
    }

    public Task<IReadOnlyList<Direccion>?> ListarDireccionesAsync(string codigoCliente, CancellationToken ct)
    {
        if (!_clientes.ContainsKey(codigoCliente))
        {
            return Task.FromResult<IReadOnlyList<Direccion>?>(null);
        }

        return Task.FromResult<IReadOnlyList<Direccion>?>(DireccionesDelCliente(codigoCliente));
    }

    public Task<ResultadoDireccion> AgregarDireccionAsync(Direccion direccion, CancellationToken ct)
    {
        if (!_clientes.ContainsKey(direccion.CodigoCliente))
        {
            return Task.FromResult(ClienteInexistente(direccion.CodigoCliente));
        }

        lock (_candadoDirecciones)
        {
            return Task.FromResult(Agregar(direccion));
        }
    }

    public Task<ResultadoDireccion> ActualizarDireccionAsync(Direccion direccion, CancellationToken ct)
    {
        if (!_clientes.ContainsKey(direccion.CodigoCliente))
        {
            return Task.FromResult(ClienteInexistente(direccion.CodigoCliente));
        }

        lock (_candadoDirecciones)
        {
            if (direccion.IdDireccion is not { } idDireccion
                || !_direcciones.TryGetValue(idDireccion, out var actual)
                || actual.CodigoCliente != direccion.CodigoCliente)
            {
                return Task.FromResult(new ResultadoDireccion(
                    TipoResultadoDireccion.Invalido,
                    Mensaje: $"La dirección {direccion.IdDireccion} no es del cliente {direccion.CodigoCliente}."));
            }

            return Task.FromResult(Reemplazar(Combinar(actual, direccion)));
        }
    }

    private List<Direccion> DireccionesDelCliente(string codigoCliente) =>
        _direcciones.Values.Where(direccion => direccion.CodigoCliente == codigoCliente).OrderBy(direccion => direccion.IdDireccion).ToList();

    private ResultadoDireccion Agregar(Direccion direccion)
    {
        _ultimaDireccion++;
        var nueva = direccion with { IdDireccion = _ultimaDireccion };
        _direcciones[_ultimaDireccion] = nueva;
        return new ResultadoDireccion(TipoResultadoDireccion.Guardada, nueva);
    }

    private ResultadoDireccion Reemplazar(Direccion direccion)
    {
        _direcciones[direccion.IdDireccion!.Value] = direccion;
        return new ResultadoDireccion(TipoResultadoDireccion.Guardada, direccion);
    }

    private static Direccion Combinar(Direccion actual, Direccion cambios) => actual with
    {
        Calle = cambios.Calle ?? actual.Calle,
        NumeroExterior = cambios.NumeroExterior ?? actual.NumeroExterior,
        NumeroInterior = cambios.NumeroInterior ?? actual.NumeroInterior,
        Colonia = cambios.Colonia ?? actual.Colonia,
        CodigoPostal = cambios.CodigoPostal,
        Municipio = cambios.Municipio ?? actual.Municipio,
        Ciudad = cambios.Ciudad ?? actual.Ciudad,
        Estado = cambios.Estado ?? actual.Estado,
        Pais = cambios.Pais ?? actual.Pais,
    };

    private static ResultadoDireccion ClienteInexistente(string codigoCliente) =>
        new(TipoResultadoDireccion.ClienteNoEncontrado, Mensaje: $"No existe el cliente {codigoCliente}.");

    public Task<ResultadoActualizar> ActualizarAsync(string codigo, CambiosCliente cambios, CancellationToken ct)
    {
        if (!_clientes.TryGetValue(codigo, out var actual))
        {
            return Task.FromResult(new ResultadoActualizar(TipoResultadoActualizar.NoEncontrado, Mensaje: $"No existe el cliente {codigo}."));
        }

        var nuevo = actual with
        {
            RazonSocial = string.IsNullOrWhiteSpace(cambios.RazonSocial) ? actual.RazonSocial : cambios.RazonSocial,
            Rfc = string.IsNullOrWhiteSpace(cambios.Rfc) ? actual.Rfc : cambios.Rfc,
            RegimenFiscal = string.IsNullOrWhiteSpace(cambios.RegimenFiscal) ? actual.RegimenFiscal : cambios.RegimenFiscal,
            UsoCfdi = string.IsNullOrWhiteSpace(cambios.UsoCfdi) ? actual.UsoCfdi : cambios.UsoCfdi,
            Email = string.IsNullOrWhiteSpace(cambios.Email) ? actual.Email : cambios.Email,
        };
        _clientes[codigo] = nuevo;
        return Task.FromResult(new ResultadoActualizar(TipoResultadoActualizar.Actualizado, nuevo));
    }

    public Task<ResultadoCrear> CrearAsync(NuevoCliente cliente, CancellationToken ct)
    {
        var nuevo = new Cliente(
            cliente.Codigo,
            cliente.RazonSocial,
            Rfc: string.IsNullOrWhiteSpace(cliente.Rfc) ? null : cliente.Rfc,
            FechaAlta: DateTime.Now.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) + " 00:00:00:000",
            Tipo: cliente.Tipo ?? 1,
            IdMoneda: 1,
            ListaPrecios: listaPrecios,
            Estatus: 1);

        return Task.FromResult(_clientes.TryAdd(cliente.Codigo, nuevo)
            ? new ResultadoCrear(TipoResultadoCrear.Creado, nuevo)
            : new ResultadoCrear(TipoResultadoCrear.YaExiste, Mensaje: $"Ya existe el cliente {cliente.Codigo}."));
    }
}
