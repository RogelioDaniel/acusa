using Acusa.Sdk.Application.Documentos;

namespace Acusa.Sdk.Worker;

/// <summary>
/// Contraseña del certificado (CSD) de cada empresa. La aplicación Acusa Worker guarda <c>worker-csd-{empresa}.dat</c> para una
/// empresa y <c>worker-csd.dat</c> para las que no tienen una propia. Se leen en cada timbrado, así que un cambio se usa sin
/// reiniciar el servicio.
/// </summary>
public sealed class ClavesCertificado(
    string? carpeta,
    string? claveEntorno = null,
    string? clavePanel = null,
    bool generalEnComercial = false) : IProveedorClaveCertificado
{
    private const string ArchivoGeneral = "worker-csd.dat";

    public bool ContrasenaGuardadaEnComercial { get; } = generalEnComercial;

    /// <summary>La contraseña de la empresa; si no tiene una propia, la general.</summary>
    public string? ObtenerClave(string empresa) => ClavePropia(empresa) ?? ClaveGeneral();

    private string? ClavePropia(string empresa)
    {
        if (string.IsNullOrWhiteSpace(empresa) || empresa.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return null;
        }

        return LeerArchivo($"worker-csd-{empresa}.dat");
    }

    private string? ClaveGeneral()
    {
        if (!string.IsNullOrEmpty(claveEntorno))
        {
            return claveEntorno;
        }

        if (ContrasenaGuardadaEnComercial)
        {
            return clavePanel;
        }

        return LeerArchivo(ArchivoGeneral) ?? clavePanel;
    }

    private string? LeerArchivo(string nombre)
    {
        if (carpeta is null)
        {
            return null;
        }

        var clave = ConfiguracionServicio.Leer(carpeta, nombre);
        return string.IsNullOrEmpty(clave) ? null : clave;
    }
}
