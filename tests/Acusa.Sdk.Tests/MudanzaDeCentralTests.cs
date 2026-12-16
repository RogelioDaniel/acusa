using System.Text.Json;
using Acusa.Contrato;
using Acusa.Orquestador;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Acusa.Sdk.Tests;

/// <summary>Al mudar Central a otro servidor las empresas conservan su número y los ids nuevos no repiten los anteriores.</summary>
public sealed class MudanzaDeCentralTests : IDisposable
{
    private readonly string _rutaBase = Path.Combine(Path.GetTempPath(), $"mudanza-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var archivo in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_rutaBase) + "*"))
        {
            File.Delete(archivo);
        }

        var paquetes = Path.ChangeExtension(_rutaBase, null) + "-paquetes-worker";
        if (Directory.Exists(paquetes))
        {
            Directory.Delete(paquetes);
        }
    }

    [Fact]
    public void Leer_ConYSinNumero_DistingueLasDos()
    {
        var empresas = EmpresaInicial.Leer("31:adHERRERIA__ELECTRICO, adNUEVA;16:adLOCALSOLUTIONIT");

        Assert.Equal([new("adHERRERIA__ELECTRICO", 31), new("adNUEVA", null), new("adLOCALSOLUTIONIT", 16)], empresas);
    }

    [Theory]
    [InlineData("31:adUNO,31:adDOS")]
    [InlineData("x:adUNO")]
    [InlineData("0:adUNO")]
    [InlineData("31:")]
    public void Leer_NumeroRepetidoOInvalido_LoRechaza(string texto)
    {
        Assert.Throws<InvalidOperationException>(() => EmpresaInicial.Leer(texto));
    }

    [Fact]
    public void PrimerArranque_EmpresasConNumero_LasConservaYLosIdsNuevosEmpiezanDondeSeIndica()
    {
        using var fabrica = CrearCentral("31:adHERRERIA__ELECTRICO,adNUEVA,16:adLOCALSOLUTIONIT", "10000");
        var almacen = fabrica.Services.GetRequiredService<Almacen>();
        var cliente = almacen.BuscarUsuarioPorEmail("prueba@acusa.local")!.ClienteId;

        var numeros = almacen.EmpresasConId(cliente).ToDictionary(empresa => empresa.Nombre, empresa => empresa.Id);
        var primerRecurso = almacen.RegistrarRecurso(cliente, "documento", "adHERRERIA__ELECTRICO", "5||1");

        Assert.Equal(31, numeros["adHERRERIA__ELECTRICO"]);
        Assert.Equal(16, numeros["adLOCALSOLUTIONIT"]);
        Assert.InRange(numeros["adNUEVA"], 32, 9999);
        Assert.InRange(primerRecurso, 10000, 10099);
    }

    [Fact]
    public void SegundoArranque_MismaConfiguracion_NoCambiaNadaNiRepiteIds()
    {
        long primero;
        using (var fabrica = CrearCentral("31:adHERRERIA__ELECTRICO", "10000"))
        {
            var almacen = fabrica.Services.GetRequiredService<Almacen>();
            primero = almacen.RegistrarRecurso(almacen.BuscarUsuarioPorEmail("prueba@acusa.local")!.ClienteId, "documento", "adHERRERIA__ELECTRICO", "5||1");
        }

        using var otraVez = CrearCentral("31:adHERRERIA__ELECTRICO", "10000");
        var almacenOtraVez = otraVez.Services.GetRequiredService<Almacen>();
        var cliente = almacenOtraVez.BuscarUsuarioPorEmail("prueba@acusa.local")!.ClienteId;

        Assert.Equal(31, Assert.Single(almacenOtraVez.EmpresasConId(cliente)).Id);
        Assert.Equal(primero, almacenOtraVez.RegistrarRecurso(cliente, "documento", "adHERRERIA__ELECTRICO", "5||1"));
        Assert.True(almacenOtraVez.RegistrarRecurso(cliente, "documento", "adHERRERIA__ELECTRICO", "5||2") > primero);
    }

    [Fact]
    public void QuitarArchivosEntregados_SoloVaciaDescargasAntiguas()
    {
        var almacen = new Almacen(_rutaBase);
        var cliente = almacen.CrearCliente("Cliente");
        var descargaAntigua = Completar(almacen, cliente, Operaciones.DocumentoObtenerArchivo, """{"archivos":[{"tipo":"pdf","base64":"JVBERg=="}]}""");
        var timbradoAntiguo = Completar(almacen, cliente, Operaciones.DocumentoEmitir, """{"uuid":"A1"}""");
        Envejecer(40);
        var descargaReciente = Completar(almacen, cliente, Operaciones.DocumentoObtenerArchivo, """{"archivos":[{"tipo":"xml","base64":"PHhtbC8+"}]}""");

        var quitadas = almacen.QuitarArchivosEntregados(TimeSpan.FromDays(30));
        var otraVez = almacen.QuitarArchivosEntregados(TimeSpan.FromDays(30));

        Assert.Equal(1, quitadas);
        Assert.Equal(0, otraVez);
        Assert.DoesNotContain("JVBERg", Resultado(almacen, cliente, descargaAntigua));
        Assert.Contains("A1", Resultado(almacen, cliente, timbradoAntiguo));
        Assert.Contains("PHhtbC8", Resultado(almacen, cliente, descargaReciente));
    }

    private static string Completar(Almacen almacen, string cliente, string tipo, string resultado)
    {
        var tarea = almacen.EncolarTarea(cliente, "adEMPRESA", tipo, "{}");
        almacen.TomarTarea(cliente, "adEMPRESA", "worker");
        almacen.RegistrarResultado(cliente, tarea, "worker", new ResultadoTarea(true, JsonDocument.Parse(resultado).RootElement.Clone(), null, null));
        return tarea;
    }

    private static string Resultado(Almacen almacen, string cliente, string tarea) =>
        JsonSerializer.Serialize(almacen.ObtenerTarea(cliente, tarea)!, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private void Envejecer(int dias)
    {
        using var conexion = new SqliteConnection($"Data Source={_rutaBase}");
        conexion.Open();
        using var comando = conexion.CreateCommand();
        comando.CommandText = "UPDATE tareas SET terminada = $fecha";
        comando.Parameters.AddWithValue("$fecha", DateTime.UtcNow.AddDays(-dias).ToString("O"));
        comando.ExecuteNonQuery();
    }

    private WebApplicationFactory<Seguridad> CrearCentral(string empresas, string primerId) =>
        new WebApplicationFactory<Seguridad>().WithWebHostBuilder(constructor =>
        {
            constructor.UseSetting("Orquestador:BaseDatos", _rutaBase);
            constructor.UseSetting("Orquestador:SecretoJwt", "secreto-de-prueba-con-mas-de-32-caracteres!!");
            constructor.UseSetting("Orquestador:ClaveAdmin", "clave-admin-de-prueba-16+");
            constructor.UseSetting("Orquestador:CorreoInicial", "prueba@acusa.local");
            constructor.UseSetting("Orquestador:ClaveInicial", "inicial-de-prueba-10+");
            constructor.UseSetting("Orquestador:EmpresasIniciales", empresas);
            constructor.UseSetting("Orquestador:PrimerId", primerId);
        });
}
