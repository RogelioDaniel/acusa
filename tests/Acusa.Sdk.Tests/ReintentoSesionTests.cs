using System.Runtime.Versioning;
using System.ServiceProcess;
using Acusa.Sdk.Application.Sesion;
using Acusa.Sdk.Worker;
using Microsoft.Extensions.Hosting;

namespace Acusa.Sdk.Tests;

public sealed class ReintentoSesionTests
{
    private static readonly TimeSpan Intervalo = TimeSpan.FromMinutes(1);

    private readonly SesionContada _sesion = new();
    private readonly RelojAjustable _reloj = new(new DateTimeOffset(2026, 12, 6, 18, 48, 0, TimeSpan.Zero));

    [Fact]
    public void ReintentarSiCorresponde_SesionEnErrorTrasElIntervalo_VuelveAIniciar()
    {
        var reintento = new ReintentoSesion(_sesion, _reloj, Intervalo, reintentaSinPersona: true);
        reintento.Iniciar();
        _sesion.Estado = Estado(EstadoSesion.Error);
        _reloj.Avanzar(Intervalo);

        var reintento1 = reintento.ReintentarSiCorresponde();

        Assert.True(reintento1);
        Assert.Equal(2, _sesion.Inicios);
    }

    [Fact]
    public void ReintentarSiCorresponde_AntesDelIntervalo_NoVuelveAIniciar()
    {
        var reintento = new ReintentoSesion(_sesion, _reloj, Intervalo, reintentaSinPersona: true);
        reintento.Iniciar();
        _sesion.Estado = Estado(EstadoSesion.Error);
        _reloj.Avanzar(TimeSpan.FromSeconds(59));

        var reintento1 = reintento.ReintentarSiCorresponde();

        Assert.False(reintento1);
        Assert.Equal(1, _sesion.Inicios);
    }

    [Fact]
    public void ReintentarSiCorresponde_InicioConDialogo_NoVuelveAIniciar()
    {
        var reintento = new ReintentoSesion(_sesion, _reloj, Intervalo, reintentaSinPersona: false);
        reintento.Iniciar();
        _sesion.Estado = Estado(EstadoSesion.Error);
        _reloj.Avanzar(TimeSpan.FromMinutes(10));

        var reintento1 = reintento.ReintentarSiCorresponde();

        Assert.False(reintento1);
        Assert.Equal(1, _sesion.Inicios);
    }

    [Fact]
    public void ReintentarSiCorresponde_SesionIniciando_NoVuelveAIniciar()
    {
        var reintento = new ReintentoSesion(_sesion, _reloj, Intervalo, reintentaSinPersona: true);
        reintento.Iniciar();
        _sesion.Estado = Estado(EstadoSesion.Iniciando);
        _reloj.Avanzar(TimeSpan.FromMinutes(10));

        var reintento1 = reintento.ReintentarSiCorresponde();

        Assert.False(reintento1);
        Assert.Equal(1, _sesion.Inicios);
    }

    [Fact]
    public void ReintentarSiCorresponde_DosVecesSeguidas_EsperaOtroIntervalo()
    {
        var reintento = new ReintentoSesion(_sesion, _reloj, Intervalo, reintentaSinPersona: true);
        reintento.Iniciar();
        _sesion.Estado = Estado(EstadoSesion.Error);
        _reloj.Avanzar(Intervalo);
        reintento.ReintentarSiCorresponde();
        _reloj.Avanzar(TimeSpan.FromSeconds(30));

        var reintento2 = reintento.ReintentarSiCorresponde();

        Assert.False(reintento2);
        Assert.Equal(2, _sesion.Inicios);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void MarcarSalidaParaReiniciar_ComoServicioDeWindows_SaleConCodigoDeFalla()
    {
        using var servicio = new ServicioDePrueba();

        PanelLocal.MarcarSalidaParaReiniciar(servicio);

        Assert.Equal(PanelLocal.CodigoSalidaParaReiniciar, servicio.ExitCode);
        Assert.NotEqual(0, servicio.ExitCode);
    }

    [Fact]
    public void MarcarSalidaParaReiniciar_EnConsola_NoFalla()
    {
        var consola = new CicloDeVidaDeConsola();

        var excepcion = Record.Exception(() => PanelLocal.MarcarSalidaParaReiniciar(consola));

        Assert.Null(excepcion);
    }

    private static EstadoSdk Estado(EstadoSesion estado) => new("Real", estado, @"C:\Compac\Empresas\adEMPRESA_DE_PRUEBA", "fSetNombrePAQ = 999986");

    private sealed class SesionContada : ISesionSdk
    {
        public EstadoSdk Estado { get; set; } = new("Real", EstadoSesion.NoIniciada, null, null);

        public int Inicios { get; private set; }

        public void Iniciar() => Inicios++;

        public Task CerrarAsync() => Task.CompletedTask;

        public Task<string?> CambiarEmpresaAsync(string rutaEmpresa) => Task.FromResult<string?>(null);
    }

    private sealed class RelojAjustable(DateTimeOffset inicio) : TimeProvider
    {
        private DateTimeOffset _ahora = inicio;

        public void Avanzar(TimeSpan lapso) => _ahora = _ahora.Add(lapso);

        public override DateTimeOffset GetUtcNow() => _ahora;
    }

    private sealed class ServicioDePrueba : ServiceBase, IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class CicloDeVidaDeConsola : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
