namespace Acusa.Sdk.Application.Productos;

/// <summary>Puerto hacia CONTPAQi para productos. Busca, lista, crea y modifica; no borra.</summary>
public interface IProductoGateway
{
    /// <summary>Devuelve <c>null</c> si no existe.</summary>
    Task<Producto?> BuscarAsync(string codigo, CancellationToken ct);

    /// <summary>Una página del catálogo de productos, paquetes y servicios.</summary>
    Task<PaginaDeCatalogo<Producto>> ListarAsync(int pagina, int porPagina, CancellationToken ct);

    /// <summary>Crea el producto ya validado. Devuelve <c>Invalido</c> si la unidad no existe.</summary>
    Task<ResultadoCrearProducto> CrearAsync(NuevoProducto producto, CancellationToken ct);

    /// <summary>Cambia solo los campos con valor de un producto que ya existe. Si algo falla no deja cambios a medias.</summary>
    Task<ResultadoActualizarProducto> ActualizarAsync(string codigo, CambiosProducto cambios, CancellationToken ct);
}
