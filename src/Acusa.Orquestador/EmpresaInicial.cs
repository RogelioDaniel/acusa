using System.Globalization;

namespace Acusa.Orquestador;

/// <summary>Empresa que se da de alta al crear la base. <c>31:adEMPRESA</c> conserva el número 31; sin número, Central asigna el siguiente.</summary>
public sealed record EmpresaInicial(string Nombre, long? Numero)
{
    public static IReadOnlyList<EmpresaInicial> Leer(string texto)
    {
        var empresas = new List<EmpresaInicial>();
        foreach (var elemento in texto.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            empresas.Add(LeerUna(elemento));
        }

        var repetido = empresas.Where(empresa => empresa.Numero is not null).GroupBy(empresa => empresa.Numero).FirstOrDefault(grupo => grupo.Count() > 1);
        if (repetido is not null)
        {
            throw new InvalidOperationException($"Orquestador:EmpresasIniciales repite el número {repetido.Key}: {string.Join(", ", repetido.Select(empresa => empresa.Nombre))}.");
        }

        return empresas;
    }

    private static EmpresaInicial LeerUna(string elemento)
    {
        var separador = elemento.IndexOf(':');
        if (separador < 0)
        {
            return new EmpresaInicial(elemento, null);
        }

        var nombre = elemento[(separador + 1)..].Trim();
        if (!long.TryParse(elemento[..separador], NumberStyles.None, CultureInfo.InvariantCulture, out var numero) || numero < 1 || nombre.Length == 0)
        {
            throw new InvalidOperationException($"Orquestador:EmpresasIniciales tiene un valor que no se entiende: «{elemento}». Use número:empresa, por ejemplo 31:adEMPRESA.");
        }

        return new EmpresaInicial(nombre, numero);
    }
}
