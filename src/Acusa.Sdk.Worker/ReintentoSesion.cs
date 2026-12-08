using Acusa.Sdk.Application.Sesion;

namespace Acusa.Sdk.Worker;

public sealed class ReintentoSesion(ISesionSdk sesion, TimeProvider reloj, TimeSpan intervalo, bool reintentaSinPersona)
{
    private DateTimeOffset _ultimoIntento = DateTimeOffset.MinValue;

    public void Iniciar()
    {
        _ultimoIntento = reloj.GetUtcNow();
        sesion.Iniciar();
    }

    public bool ReintentarSiCorresponde()
    {
        if (!reintentaSinPersona || sesion.Estado.Estado != EstadoSesion.Error)
        {
            return false;
        }

        var ahora = reloj.GetUtcNow();
        if (ahora - _ultimoIntento < intervalo)
        {
            return false;
        }

        _ultimoIntento = ahora;
        sesion.Iniciar();
        return true;
    }
}
