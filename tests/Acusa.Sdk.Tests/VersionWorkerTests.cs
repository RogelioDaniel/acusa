using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

public sealed class VersionWorkerTests
{
    [Fact]
    public void VersionWorker_ComparadaConElProyecto_EsLaMismaVersion()
    {
        var versionDelProyecto = typeof(ClienteOrquestador).Assembly.GetName().Version!.ToString(3);

        Assert.Equal(ClienteOrquestador.VersionWorker, versionDelProyecto);
    }
}
