using System.Security.Cryptography;
using System.Text;
using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

public sealed class ClavesCertificadoTests : IDisposable
{
    private const string EmpresaConClave = "adEMPRESA_A";
    private const string EmpresaSinClave = "adEMPRESA_B";

    private readonly string _carpeta = Path.Combine(Path.GetTempPath(), "acusa-csd-" + Guid.NewGuid().ToString("N"));

    public ClavesCertificadoTests() => Directory.CreateDirectory(_carpeta);

    public void Dispose() => Directory.Delete(_carpeta, recursive: true);

    private void Guardar(string archivo, string valor)
    {
        var cifrado = ProtectedData.Protect(Encoding.UTF8.GetBytes(valor), Encoding.UTF8.GetBytes("acusa-worker"), DataProtectionScope.LocalMachine);
        File.WriteAllBytes(Path.Combine(_carpeta, archivo), cifrado);
    }

    [Fact]
    public void ObtenerClave_EmpresaConClavePropia_DevuelveLaPropia()
    {
        Guardar("worker-csd.dat", "general");
        Guardar($"worker-csd-{EmpresaConClave}.dat", "propia");
        var claves = new ClavesCertificado(_carpeta);

        Assert.Equal("propia", claves.ObtenerClave(EmpresaConClave));
    }

    [Fact]
    public void ObtenerClave_EmpresaSinClavePropia_DevuelveLaGeneral()
    {
        Guardar("worker-csd.dat", "general");
        Guardar($"worker-csd-{EmpresaConClave}.dat", "propia");
        var claves = new ClavesCertificado(_carpeta);

        Assert.Equal("general", claves.ObtenerClave(EmpresaSinClave));
    }

    [Fact]
    public void ObtenerClave_ArchivoCambiadoDespuesDeArrancar_DevuelveLaNueva()
    {
        Guardar($"worker-csd-{EmpresaConClave}.dat", "anterior");
        var claves = new ClavesCertificado(_carpeta);
        Assert.Equal("anterior", claves.ObtenerClave(EmpresaConClave));

        Guardar($"worker-csd-{EmpresaConClave}.dat", "nueva");

        Assert.Equal("nueva", claves.ObtenerClave(EmpresaConClave));
    }

    [Fact]
    public void ObtenerClave_GeneralEnComercial_IgnoraElArchivoGeneralYConservaLaPropia()
    {
        Guardar("worker-csd.dat", "general");
        Guardar($"worker-csd-{EmpresaConClave}.dat", "propia");
        var claves = new ClavesCertificado(_carpeta, generalEnComercial: true);

        Assert.Equal("propia", claves.ObtenerClave(EmpresaConClave));
        Assert.Null(claves.ObtenerClave(EmpresaSinClave));
        Assert.True(claves.ContrasenaGuardadaEnComercial);
    }

    [Fact]
    public void ObtenerClave_VariableDeEntorno_ReemplazaSoloALaGeneral()
    {
        Guardar("worker-csd.dat", "general");
        Guardar($"worker-csd-{EmpresaConClave}.dat", "propia");
        var claves = new ClavesCertificado(_carpeta, claveEntorno: "entorno", clavePanel: "panel");

        Assert.Equal("propia", claves.ObtenerClave(EmpresaConClave));
        Assert.Equal("entorno", claves.ObtenerClave(EmpresaSinClave));
    }

    [Fact]
    public void ObtenerClave_SinArchivos_DevuelveLaDelPanel()
    {
        var claves = new ClavesCertificado(_carpeta, clavePanel: "panel");

        Assert.Equal("panel", claves.ObtenerClave(EmpresaSinClave));
    }

    [Fact]
    public void ObtenerClave_NadaGuardado_DevuelveNulo()
    {
        var claves = new ClavesCertificado(_carpeta);

        Assert.Null(claves.ObtenerClave(EmpresaSinClave));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"..\worker-sdk")]
    [InlineData("a/b")]
    public void ObtenerClave_NombreDeEmpresaNoValido_NoLeeArchivosPropios(string empresa)
    {
        Guardar("worker-csd.dat", "general");
        var claves = new ClavesCertificado(_carpeta);

        Assert.Equal("general", claves.ObtenerClave(empresa));
    }
}
