namespace FlexDecoder.Modes.Atsc3.Tests;

/// <summary>Subframe structure and cell multiplexing (A/322 §7.2, §8.1).</summary>
public sealed class FramingTests
{
    private static SubframeLayout Layout(int fft, int pattern, int cred, bool sbs = false, int nulls = 0) =>
        new(new L1DetailSubframe
        {
            FftSize = fft, GuardInterval = 5, ScatteredPilotPattern = pattern, ReducedCarriers = cred,
            NumOfdmSymbols = 15, SbsFirst = sbs, SbsLast = sbs, SbsNullCells = nulls,
        }, 1, 1, 0);

    // A/322 Tables 7.3 and 7.4: data cells per data symbol, C_red_coeff 0–4.
    [Theory]
    [InlineData(0, 0, new[] { 5711, 5631, 5552, 5473, 5394 })]      // 8K SP3_2
    [InlineData(0, 1, new[] { 6285, 6197, 6110, 6023, 5936 })]      // 8K SP3_4
    [InlineData(0, 7, new[] { 6645, 6552, 6460, 6368, 6276 })]      // 8K SP8_4
    [InlineData(0, 8, new[] { 6575, 6483, 6392, 6301, 6210 })]      // 8K SP12_2
    [InlineData(0, 11, new[] { 6753, 6660, 6565, 6473, 6378 })]     // 8K SP16_4
    [InlineData(0, 14, new[] { 6755, 6661, 6567, 6474, 6380 })]     // 8K SP32_2
    [InlineData(0, 15, new[] { 6807, 6714, 6619, 6524, 6429 })]     // 8K SP32_4
    [InlineData(1, 0, new[] { 11423, 11263, 11106, 10947, 10789 })] // 16K SP3_2
    [InlineData(1, 7, new[] { 13293, 13107, 12924, 12739, 12555 })] // 16K SP8_4
    [InlineData(1, 8, new[] { 13151, 12967, 12786, 12603, 12421 })] // 16K SP12_2
    [InlineData(1, 10, new[] { 13295, 13109, 12926, 12741, 12557 })] // 16K SP16_2
    [InlineData(1, 13, new[] { 13581, 13391, 13204, 13015, 12827 })] // 16K SP24_4
    [InlineData(1, 15, new[] { 13617, 13428, 13239, 13051, 12861 })] // 16K SP32_4
    [InlineData(2, 0, new[] { 22847, 22527, 22213, 21895, 21579 })] // 32K SP3_2
    [InlineData(2, 4, new[] { 25151, 24799, 24453, 24103, 23755 })] // 32K SP6_2
    [InlineData(2, 6, new[] { 25727, 25367, 25013, 24655, 24299 })] // 32K SP8_2
    [InlineData(2, 8, new[] { 26303, 25935, 25573, 25207, 24843 })] // 32K SP12_2
    [InlineData(2, 10, new[] { 26591, 26219, 25853, 25483, 25115 })] // 32K SP16_2
    [InlineData(2, 12, new[] { 26879, 26503, 26133, 25759, 25387 })] // 32K SP24_2
    [InlineData(2, 14, new[] { 27023, 26645, 26273, 25897, 25523 })] // 32K SP32_2
    public void Data_cells_per_data_symbol_match_tables_7_3_and_7_4(int fft, int pattern, int[] expected)
    {
        for (int cred = 0; cred <= 4; cred++)
            Assert.Equal(expected[cred], Layout(fft, pattern, cred).DataCells);
    }

    // A/322 Tables 7.5 and 7.6: total data cells per subframe boundary symbol.
    [Theory]
    [InlineData(0, 0, new[] { 4560, 4496, 4433, 4370, 4307 })]  // 8K SP3
    [InlineData(0, 6, new[] { 6000, 5916, 5833, 5750, 5667 })]  // 8K SP8
    [InlineData(1, 0, new[] { 9120, -1, -1, -1, -1 })]          // 16K SP3
    [InlineData(1, 2, new[] { 10272, -1, -1, -1, -1 })]         // 16K SP4
    [InlineData(1, 4, new[] { 11424, -1, -1, -1, -1 })]         // 16K SP6
    [InlineData(1, 6, new[] { 12000, -1, -1, -1, -1 })]         // 16K SP8
    [InlineData(1, 8, new[] { 12576, -1, -1, -1, -1 })]         // 16K SP12
    [InlineData(1, 10, new[] { 12864, -1, -1, -1, -1 })]        // 16K SP16
    [InlineData(1, 12, new[] { 13152, -1, -1, -1, -1 })]        // 16K SP24
    [InlineData(1, 14, new[] { 13296, -1, -1, -1, -1 })]        // 16K SP32
    public void Boundary_symbol_cells_match_tables_7_5_and_7_6(int fft, int pattern, int[] expected)
    {
        for (int cred = 0; cred <= 4; cred++)
            if (expected[cred] >= 0)
                Assert.Equal(expected[cred], Layout(fft, pattern, cred, sbs: true).BoundaryCells);
    }

    [Fact]
    public void Boundary_null_cells_split_between_the_band_edges()
    {
        var layout = Layout(1, 4, 0, sbs: true, nulls: 101);
        var b = layout.Symbol(0);
        Assert.True(layout.IsBoundary(0));
        Assert.True(layout.IsBoundary(15));
        Assert.False(layout.IsBoundary(1));
        Assert.Equal(50, b.NullHead);
        Assert.Equal(51, b.NullTail);
        Assert.Equal(11424 - 101, b.ActiveCells);
        Assert.Equal((2 * (11424 - 101)) + (14 * layout.DataCells), layout.SymbolCells);
    }

    [Fact]
    public void Scattered_pilots_move_by_dx_each_symbol()
    {
        var layout = Layout(1, 5, 0); // SP6_4
        for (int j = 0; j < 4; j++)
        {
            var pilots = layout.Symbol(j).Pilots.Select(p => p.Carrier).ToHashSet();
            Assert.Contains(6 * j, pilots);
            Assert.Contains((6 * j) + 24, pilots);
            Assert.Contains(0, pilots);
            Assert.Contains(layout.Carriers - 1, pilots);
        }
    }

    [Fact]
    public void Dispersed_plps_follow_the_subslice_formula()
    {
        // A/322 Table 7.10, PLP B: size 33, start 50, 11 subslices every 10 cells.
        var plp = new L1DetailPlp { Size = 33, Start = 50, Type = 1, NumSubslices = 10, SubsliceInterval = 10 };
        var cells = CellMultiplexer.Indices(plp);
        Assert.Equal([50, 51, 52, 60, 61, 62, 70], cells.Take(7));
        Assert.Equal(152, cells[^1]);
    }

    [Fact]
    public void Dummy_cells_follow_the_scrambling_sequence()
    {
        var d = CellMultiplexer.Dummy(8);
        // The sequence starts 1100 0000.
        Assert.Equal([-1.0, -1, 1, 1, 1, 1, 1, 1], d.Select(c => c.Real));
        Assert.All(d, c => Assert.Equal(0, c.Imaginary));
    }
}
