namespace Acusa.Orquestador;

/// <summary>
/// Una vez al día quita de la base el contenido de los XML y PDF que ya se entregaron hace más de <see cref="Opciones.DiasConArchivos"/> días.
/// Los originales siguen en CONTPAQi Comercial y se pueden volver a descargar. Con 0 no quita nada.
/// </summary>
public sealed class DepuradorDeArchivos(Almacen almacen, Opciones opciones, ILogger<DepuradorDeArchivos> bitacora) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken parada)
    {
        if (opciones.DiasConArchivos <= 0)
        {
            return;
        }

        using var reloj = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try
            {
                var tareas = almacen.QuitarArchivosEntregados(TimeSpan.FromDays(opciones.DiasConArchivos));
                bitacora.LogInformation("Se quitó el contenido de {Tareas} descarga(s) con más de {Dias} días.", tareas, opciones.DiasConArchivos);
            }
            catch (Exception excepcion)
            {
                bitacora.LogError(excepcion, "No se pudo quitar el contenido de las descargas antiguas.");
            }
        }
        while (await reloj.WaitForNextTickAsync(parada));
    }
}
