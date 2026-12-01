using System.Text.Json;
using Acusa.Contrato;

namespace Acusa.Orquestador.Facturacion;

/// <summary>Resultado de una orden mandada al worker y esperada en la misma llamada.</summary>
/// <param name="Ok">La operación se completó.</param>
/// <param name="EnCurso">Pasó el tiempo de espera sin respuesta: la tarea sigue en la cola.</param>
/// <param name="Repetida">La llave ya tenía una tarea: el resultado es el de esa tarea y no de una ejecución nueva.</param>
public sealed record ResultadoOrden(bool Ok, JsonElement? Datos, string? Error, int? CodigoSdk, bool EnCurso, string? TareaId, bool Repetida = false);

/// <summary>Manda una orden a un worker y espera su resultado. Se separa para poder probar el servicio sin una cola real.</summary>
public interface IEjecutorOrdenes
{
    Task<ResultadoOrden> EjecutarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct);

    Task<ResultadoOrden> EncolarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct);
}

/// <summary>Ejecuta las órdenes por la cola de Central: las encola, avisa al worker y espera el resultado.</summary>
public sealed class EjecutorCola(Almacen almacen, Notificador notificador, Opciones opciones) : IEjecutorOrdenes
{
    public const string MensajeOrdenCambiada = "La orden cambió respecto a un intento anterior con la misma llave.";

    public Task<ResultadoOrden> EncolarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct)
    {
        var encolada = Encolar(clienteId, empresa, tipo, payload, llave);
        return Task.FromResult(encolada.Rechazo ?? new ResultadoOrden(false, null, null, null, true, encolada.TareaId));
    }

    public async Task<ResultadoOrden> EjecutarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct)
    {
        var encolada = Encolar(clienteId, empresa, tipo, payload, llave);
        if (encolada.Rechazo is not null)
        {
            return encolada.Rechazo;
        }

        var id = encolada.TareaId!;
        var segundos = Math.Clamp(PeticionActual.EsperaSegundos ?? opciones.FacturacionEsperaSegundos, 1, Math.Max(1, opciones.FacturacionEsperaMaximaSegundos));
        var espera = TimeSpan.FromSeconds(segundos);
        if (PeticionActual.Inicio is { } inicio)
        {
            espera -= DateTimeOffset.UtcNow - inicio;
        }

        if (espera <= TimeSpan.Zero)
        {
            return new ResultadoOrden(false, null, "El worker no respondió a tiempo; la tarea sigue en la cola.", null, true, id);
        }

        var tarea = await notificador.EsperarResultadoAsync(almacen, clienteId, id, espera, ct);
        return tarea?.Estado switch
        {
            EstadoTarea.Completada => new ResultadoOrden(true, tarea.Resultado, null, null, false, id, encolada.Repetida),
            EstadoTarea.Fallida => new ResultadoOrden(false, null, tarea.Error ?? "La operación no se completó.", tarea.CodigoSdk, false, id),
            _ => new ResultadoOrden(false, null, "El worker no respondió a tiempo; la tarea sigue en la cola.", null, true, id),
        };
    }

    private (string? TareaId, bool Repetida, ResultadoOrden? Rechazo) Encolar(string clienteId, string empresa, string tipo, object payload, string? llave)
    {
        if (!almacen.EmpresaDelCliente(clienteId, empresa))
        {
            return (null, false, new ResultadoOrden(false, null, $"La empresa '{empresa}' no está registrada para este cliente.", null, false, null));
        }

        var json = JsonSerializer.Serialize(payload);
        if (json.Length > opciones.MaxPayloadBytes)
        {
            return (null, false, new ResultadoOrden(false, null, $"La orden excede {opciones.MaxPayloadBytes} caracteres.", null, false, null));
        }

        if (!string.IsNullOrEmpty(llave))
        {
            var r = almacen.EncolarIdempotente(clienteId, empresa, tipo, json, llave, PeticionActual.Texto);
            if (r.Conflicto)
            {
                return (null, false, new ResultadoOrden(false, null, MensajeOrdenCambiada, null, false, r.Id));
            }

            if (!r.Repetida)
            {
                notificador.TareaEncolada();
            }

            return (r.Id, r.Repetida, null);
        }

        var encolada = almacen.EncolarSinDuplicar(clienteId, empresa, tipo, json, PeticionActual.Texto);
        if (!encolada.Repetida)
        {
            notificador.TareaEncolada();
        }

        return (encolada.Id, encolada.Repetida, null);
    }
}
