namespace Acusa.Sdk.Application;

/// <summary>Una página de un catálogo de CONTPAQi Comercial, en el orden en que lo recorre el SDK.</summary>
/// <param name="Pagina">Número de página pedido; la primera es 1.</param>
/// <param name="PorPagina">Elementos por página pedidos.</param>
/// <param name="Total">Elementos del catálogo que cumplen el filtro, en todas las páginas.</param>
/// <param name="Elementos">Los de esta página; vacío si la página pasa del final.</param>
public sealed record PaginaDeCatalogo<T>(int Pagina, int PorPagina, int Total, IReadOnlyList<T> Elementos)
{
    /// <summary>Arma la página a partir de la lista completa ya filtrada y ordenada.</summary>
    public static PaginaDeCatalogo<T> De(IReadOnlyList<T> todos, int pagina, int porPagina)
    {
        var desde = (long)(pagina - 1) * porPagina;
        var elementos = todos.Skip((int)Math.Min(desde, todos.Count)).Take(porPagina).ToList();
        return new PaginaDeCatalogo<T>(pagina, porPagina, todos.Count, elementos);
    }
}
