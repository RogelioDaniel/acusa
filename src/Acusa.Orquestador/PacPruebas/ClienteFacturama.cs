using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Acusa.Orquestador.PacPruebas;

public sealed record RespuestaFacturama(bool Ok, string? Id, string? Uuid, string? Estado, string? Problema);

public sealed class ClienteFacturama(HttpClient http, string usuario, string clave)
{
    private const int LargoMaximoDelProblema = 600;

    public async Task<RespuestaFacturama> TimbrarAsync(JsonObject cuerpo, CancellationToken cancelacion)
    {
        using var solicitud = new HttpRequestMessage(HttpMethod.Post, "3/cfdis")
        {
            Content = new StringContent(cuerpo.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var respuesta = await EnviarAsync(solicitud, cancelacion);
        var texto = await respuesta.Content.ReadAsStringAsync(cancelacion);
        if (!respuesta.IsSuccessStatusCode)
        {
            return new RespuestaFacturama(false, null, null, null, Problema(respuesta, texto));
        }

        var datos = JsonNode.Parse(texto);
        var uuid = datos?["Complement"]?["TaxStamp"]?["Uuid"]?.GetValue<string>();
        return new RespuestaFacturama(true, datos?["Id"]?.GetValue<string>(), uuid, datos?["Status"]?.GetValue<string>(), null);
    }

    public async Task<RespuestaFacturama> CancelarAsync(string id, string motivo, string? uuidSustituto, CancellationToken cancelacion)
    {
        var ruta = new StringBuilder("cfdi/").Append(Uri.EscapeDataString(id)).Append("?type=issued&motive=").Append(Uri.EscapeDataString(motivo));
        if (motivo == "01" && !string.IsNullOrWhiteSpace(uuidSustituto))
        {
            ruta.Append("&uuidReplacement=").Append(Uri.EscapeDataString(uuidSustituto));
        }

        using var solicitud = new HttpRequestMessage(HttpMethod.Delete, ruta.ToString());
        using var respuesta = await EnviarAsync(solicitud, cancelacion);
        var texto = await respuesta.Content.ReadAsStringAsync(cancelacion);
        if (!respuesta.IsSuccessStatusCode)
        {
            return new RespuestaFacturama(false, id, null, null, Problema(respuesta, texto));
        }

        var datos = JsonNode.Parse(texto);
        var estado = datos?["Status"]?.GetValue<string>();
        if (estado is not ("canceled" or "pending"))
        {
            return new RespuestaFacturama(false, id, datos?["Uuid"]?.GetValue<string>(), estado, datos?["Message"]?.GetValue<string>() ?? "Facturama no canceló el CFDI.");
        }

        return new RespuestaFacturama(true, id, datos?["Uuid"]?.GetValue<string>(), estado, null);
    }

    private Task<HttpResponseMessage> EnviarAsync(HttpRequestMessage solicitud, CancellationToken cancelacion)
    {
        var credenciales = Convert.ToBase64String(Encoding.UTF8.GetBytes(usuario + ":" + clave));
        solicitud.Headers.Authorization = new AuthenticationHeaderValue("Basic", credenciales);
        return http.SendAsync(solicitud, cancelacion);
    }

    private static string Problema(HttpResponseMessage respuesta, string texto)
    {
        var codigo = ((int)respuesta.StatusCode).ToString(CultureInfo.InvariantCulture);
        if ((int)respuesta.StatusCode == 401)
        {
            return "Facturama respondió 401: el usuario o la contraseña del sandbox no son válidos.";
        }

        var partes = new List<string>();
        try
        {
            if (JsonNode.Parse(texto) is JsonObject error)
            {
                if (error["Message"]?.GetValue<string>() is { } mensaje)
                {
                    partes.Add(mensaje);
                }

                if (error["ModelState"] is JsonObject detalles)
                {
                    foreach (var detalle in detalles)
                    {
                        partes.AddRange(Mensajes(detalle.Value));
                    }
                }
            }
        }
        catch (JsonException)
        {
            partes.Clear();
        }

        var problema = string.Join(" ", partes);
        if (problema.Length == 0)
        {
            problema = texto;
        }

        if (problema.Length > LargoMaximoDelProblema)
        {
            problema = problema[..LargoMaximoDelProblema];
        }

        return $"Facturama respondió {codigo}: {problema}";
    }

    private static IEnumerable<string> Mensajes(JsonNode? nodo)
    {
        if (nodo is JsonArray lista)
        {
            return lista.Select(elemento => elemento?.ToString() ?? string.Empty).Where(texto => texto.Length > 0);
        }

        if (nodo is null)
        {
            return [];
        }

        return [nodo.ToString()];
    }
}
