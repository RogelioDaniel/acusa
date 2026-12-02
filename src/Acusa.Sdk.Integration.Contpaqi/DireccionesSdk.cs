using System.Globalization;
using System.Text;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Integration.Contpaqi.Native;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>Dirección de admDomicilios con el catálogo al que pertenece.</summary>
internal sealed record DireccionRegistrada(int IdCatalogo, int TipoCatalogo, Direccion Datos);

/// <summary>Recorre las direcciones de admDomicilios con el SDK y escribe sus campos.</summary>
internal static class DireccionesSdk
{
    public const int CatalogoClientes = 1;
    public const int CatalogoDocumentos = 3;
    public const int TipoEnvio = 1;
    private const int LimiteRegistros = 200_000;

    public static List<DireccionRegistrada> DelCliente(TrazaSdk traza, string codigoCliente, int idCliente)
    {
        var direcciones = new List<DireccionRegistrada>();
        traza.Llamar(
            $"recorrer direcciones del cliente '{codigoCliente}' (fPosPrimerDireccion/fPosSiguienteDireccion)",
            () =>
            {
                Recorrer(idDireccion =>
                {
                    if (Entero(Leer("CIDCATALOGO")) == idCliente && Entero(Leer("CTIPOCATALOGO")) == CatalogoClientes)
                    {
                        direcciones.Add(Actual(codigoCliente, idDireccion));
                    }

                    return true;
                });
                return 0;
            },
            valor: () => $"{direcciones.Count} direcciones");
        return direcciones;
    }

    /// <summary>Busca la dirección por su id y deja el SDK posicionado en ella. Devuelve <c>null</c> si no existe.</summary>
    public static DireccionRegistrada? Posicionar(TrazaSdk traza, string codigoCliente, int idDireccion)
    {
        DireccionRegistrada? encontrada = null;
        traza.Llamar(
            $"buscar la dirección {idDireccion} (fPosPrimerDireccion/fPosSiguienteDireccion)",
            () =>
            {
                Recorrer(idActual =>
                {
                    if (idActual != idDireccion)
                    {
                        return true;
                    }

                    encontrada = Actual(codigoCliente, idActual);
                    return false;
                });
                return 0;
            },
            valor: () => DescribirBusqueda(encontrada));
        return encontrada;
    }

    private static string DescribirBusqueda(DireccionRegistrada? encontrada)
    {
        if (encontrada is null)
        {
            return "no existe";
        }

        return "encontrada";
    }

    public static List<(string Campo, string Valor)> CamposConValor(Direccion direccion)
    {
        var campos = new List<(string Campo, string Valor)>();
        foreach (var (campo, valor) in Campos(direccion))
        {
            if (!string.IsNullOrWhiteSpace(valor))
            {
                campos.Add((campo, valor));
            }
        }

        return campos;
    }

    public static List<(string Campo, string Valor)> TodosLosCampos(Direccion direccion) =>
        Campos(direccion).Select(campo => (campo.Campo, campo.Valor ?? string.Empty)).ToList();

    public static string Leer(string campo)
    {
        var valor = new StringBuilder(512);
        var resultado = SdkNative.fLeeDatoDireccion(campo, valor, valor.Capacity);
        if (resultado != 0)
        {
            return string.Empty;
        }

        return valor.ToString().Trim();
    }

    public static int Entero(string texto)
    {
        if (decimal.TryParse(texto, NumberStyles.Number, CultureInfo.InvariantCulture, out var numero))
        {
            return (int)numero;
        }

        return 0;
    }

    private static IEnumerable<(string Campo, string? Valor)> Campos(Direccion direccion) =>
    [
        ("CNOMBRECALLE", direccion.Calle),
        ("CNUMEROEXTERIOR", direccion.NumeroExterior),
        ("CNUMEROINTERIOR", direccion.NumeroInterior),
        ("CCOLONIA", direccion.Colonia),
        ("CCODIGOPOSTAL", direccion.CodigoPostal),
        ("CMUNICIPIO", direccion.Municipio),
        ("CCIUDAD", direccion.Ciudad),
        ("CESTADO", direccion.Estado),
        ("CPAIS", direccion.Pais),
    ];

    private static void Recorrer(Func<int, bool> visitar)
    {
        var resultado = SdkNative.fPosPrimerDireccion();
        var anterior = -1;
        var vueltas = 0;
        while (resultado == 0 && vueltas < LimiteRegistros)
        {
            vueltas++;
            var idDireccion = Entero(Leer("CIDDIRECCION"));
            if (idDireccion == anterior)
            {
                return;
            }

            anterior = idDireccion;
            if (!visitar(idDireccion))
            {
                return;
            }

            resultado = SdkNative.fPosSiguienteDireccion();
        }
    }

    private static DireccionRegistrada Actual(string codigoCliente, int idDireccion)
    {
        var datos = new Direccion(
            codigoCliente,
            Entero(Leer("CTIPODIRECCION")),
            Opcional(Leer("CNOMBRECALLE")),
            Opcional(Leer("CNUMEROEXTERIOR")),
            Opcional(Leer("CNUMEROINTERIOR")),
            Opcional(Leer("CCOLONIA")),
            Leer("CCODIGOPOSTAL"),
            Opcional(Leer("CMUNICIPIO")),
            Opcional(Leer("CCIUDAD")),
            Opcional(Leer("CESTADO")),
            Opcional(Leer("CPAIS")),
            idDireccion);
        return new DireccionRegistrada(Entero(Leer("CIDCATALOGO")), Entero(Leer("CTIPOCATALOGO")), datos);
    }

    private static string? Opcional(string texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return null;
        }

        return texto;
    }
}
