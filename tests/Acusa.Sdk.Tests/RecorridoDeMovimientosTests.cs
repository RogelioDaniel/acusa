using System.Globalization;
using Acusa.Sdk.Integration.Contpaqi;

namespace Acusa.Sdk.Tests;

/// <summary>Recorrido de admMovimientos como lo hace el SDK: fPosPrimer, fPosSiguiente y fPosEOF sobre un cursor.</summary>
public sealed class RecorridoDeMovimientosTests
{
    private sealed record Registro(int IdMovimiento, int IdDocumento, int Numero, int IdProducto, decimal Unidades = 1m, string Observaciones = "");

    /// <summary>
    /// Cursor del SDK simulado. Al final, <c>fPosSiguiente</c> puede devolver un código distinto de 0, o devolver 0 y quedarse en
    /// el último registro con fin de archivo, según <paramref name="siguienteSinErrorAlFinal"/>.
    /// </summary>
    private sealed class CursorDelSdk(IReadOnlyList<Registro> registros, bool siguienteSinErrorAlFinal = false, bool sinFinDeArchivo = false)
    {
        private int _posicion;
        private bool _finDeArchivo;

        public int Lecturas { get; private set; }

        public int Primero()
        {
            if (registros.Count == 0)
            {
                return 1;
            }

            _posicion = 0;
            _finDeArchivo = false;
            return 0;
        }

        public int Siguiente()
        {
            if (_posicion + 1 < registros.Count)
            {
                _posicion++;
                return 0;
            }

            if (!sinFinDeArchivo)
            {
                _finDeArchivo = true;
            }

            if (siguienteSinErrorAlFinal)
            {
                return 0;
            }

            return 1;
        }

        public int FinDelArchivo()
        {
            if (_finDeArchivo)
            {
                return 1;
            }

            return 0;
        }

        public string Leer(string campo)
        {
            Lecturas++;
            var registro = registros[_posicion];
            return campo switch
            {
                "CIDMOVIMIENTO" => registro.IdMovimiento.ToString(CultureInfo.InvariantCulture),
                "CIDDOCUMENTO" => registro.IdDocumento.ToString(CultureInfo.InvariantCulture),
                "CNUMEROMOVIMIENTO" => registro.Numero.ToString(CultureInfo.InvariantCulture),
                "CIDPRODUCTO" => registro.IdProducto.ToString(CultureInfo.InvariantCulture),
                "CUNIDADES" => registro.Unidades.ToString(CultureInfo.InvariantCulture),
                "CPRECIO" => "100.5",
                "CNETO" => "201",
                "CPORCENTAJEIMPUESTO1" => "16",
                "CIMPUESTO1" => "32.16",
                "CTOTAL" => "233.16",
                "COBSERVAMOV" => registro.Observaciones,
                _ => string.Empty,
            };
        }
    }

    private static IReadOnlyList<MovimientoLeido> Recorrer(int idDocumento, CursorDelSdk cursor) =>
        RecorridoDeMovimientos.DelDocumento(idDocumento, cursor.Primero, cursor.Siguiente, cursor.FinDelArchivo, cursor.Leer);

    [Fact]
    public void Solo_toma_los_movimientos_del_documento_ordenados_por_numero()
    {
        var cursor = new CursorDelSdk(
        [
            new Registro(11, 7, 2, 4),
            new Registro(12, 8, 1, 4),
            new Registro(10, 7, 1, 5),
        ]);

        var movimientos = Recorrer(7, cursor);

        Assert.Equal([10, 11], movimientos.Select(leido => leido.Movimiento.Id));
        Assert.Equal([5, 4], movimientos.Select(leido => leido.IdProducto));
    }

    [Fact]
    public void Lee_los_importes_del_movimiento()
    {
        var cursor = new CursorDelSdk([new Registro(10, 7, 1, 5, 2m)]);

        var movimiento = Assert.Single(Recorrer(7, cursor)).Movimiento;

        Assert.Equal(2m, movimiento.Unidades);
        Assert.Equal(100.5m, movimiento.Precio);
        Assert.Equal(201m, movimiento.Neto);
        Assert.Equal(16m, movimiento.IvaPorcentaje);
        Assert.Equal(32.16m, movimiento.Iva);
        Assert.Equal(233.16m, movimiento.Total);
        Assert.Equal(0m, movimiento.RetencionIva);
        Assert.Equal(string.Empty, movimiento.ProductoCodigo);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData(" Mes de diciembre", "Mes de diciembre")]
    public void Las_observaciones_se_leen_sin_el_espacio_que_las_separa_del_nombre(string guardadas, string? leidas)
    {
        var cursor = new CursorDelSdk([new Registro(10, 7, 1, 5, Observaciones: guardadas)]);

        Assert.Equal(leidas, Assert.Single(Recorrer(7, cursor)).Movimiento.Observaciones);
    }

    [Fact]
    public void Al_final_se_detiene_aunque_fPosSiguiente_no_devuelva_error()
    {
        var cursor = new CursorDelSdk([new Registro(10, 7, 1, 5), new Registro(11, 7, 2, 5)], siguienteSinErrorAlFinal: true);

        var movimientos = Recorrer(7, cursor);

        Assert.Equal([10, 11], movimientos.Select(leido => leido.Movimiento.Id));
    }

    [Fact]
    public void Si_el_sdk_se_queda_en_el_mismo_registro_no_lo_repite()
    {
        var cursor = new CursorDelSdk([new Registro(10, 7, 1, 5), new Registro(11, 7, 2, 5)], siguienteSinErrorAlFinal: true, sinFinDeArchivo: true);

        var movimientos = Recorrer(7, cursor);

        Assert.Equal([10, 11], movimientos.Select(leido => leido.Movimiento.Id));
    }

    [Fact]
    public void Sin_movimientos_no_lee_nada()
    {
        var cursor = new CursorDelSdk([]);

        Assert.Empty(Recorrer(7, cursor));
        Assert.Equal(0, cursor.Lecturas);
    }
}
