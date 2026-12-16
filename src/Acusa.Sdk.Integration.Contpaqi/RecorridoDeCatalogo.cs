using Acusa.Sdk.Application;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>
/// Recorre un catálogo del SDK (clientes, productos) con sus funciones fPosPrimer y fPosSiguiente y arma una página.
/// Lee sin traza: un catálogo grande escribiría miles de líneas en la bitácora.
/// </summary>
internal static class RecorridoDeCatalogo
{
    public const int LimiteRegistros = 200_000;

    /// <summary>Id del registro «(Ninguno)» que CONTPAQi guarda en cada catálogo; no es un cliente ni un producto.</summary>
    private const int IdRegistroNinguno = 0;

    /// <summary>
    /// Cuenta todos los registros que cumplen <paramref name="incluir"/> y lee solo los de la página pedida.
    /// </summary>
    /// <param name="primero">fPosPrimer del catálogo; 0 si se posicionó.</param>
    /// <param name="siguiente">fPosSiguiente del catálogo; 0 si avanzó.</param>
    /// <param name="idActual">Id interno del registro en el que está el SDK.</param>
    /// <param name="incluir">Si el registro actual entra en el catálogo pedido (por ejemplo, clientes sin proveedores).</param>
    /// <param name="leer">Lee el registro actual.</param>
    public static PaginaDeCatalogo<T> Pagina<T>(
        int pagina, int porPagina, Func<int> primero, Func<int> siguiente, Func<int> idActual, Func<bool> incluir, Func<T> leer)
    {
        var desde = (long)(pagina - 1) * porPagina;
        var elementos = new List<T>();
        var total = 0;
        Recorrer(primero, siguiente, idActual, () =>
        {
            if (!incluir())
            {
                return;
            }

            if (total >= desde && elementos.Count < porPagina)
            {
                elementos.Add(leer());
            }

            total++;
        });
        return new PaginaDeCatalogo<T>(pagina, porPagina, total, elementos);
    }

    /// <summary>
    /// Visita cada registro una vez y salta el registro «(Ninguno)». Se detiene cuando fPosSiguiente devuelve un código
    /// distinto de 0, cuando el id ya salió antes (al final del catálogo el SDK puede quedarse en un registro, incluso el de
    /// id 0) o al llegar al límite.
    /// </summary>
    private static void Recorrer(Func<int> primero, Func<int> siguiente, Func<int> idActual, Action visitar)
    {
        var vistos = new HashSet<int>();
        var resultado = primero();
        while (resultado == 0 && vistos.Count < LimiteRegistros)
        {
            var id = idActual();
            if (!vistos.Add(id))
            {
                return;
            }

            if (id != IdRegistroNinguno)
            {
                visitar();
            }

            resultado = siguiente();
        }
    }
}
