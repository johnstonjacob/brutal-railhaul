using Brutal.Numerics;

namespace Railhaul.Gfx;

/// <summary>
/// A 3x5 pixel font drawn as rectangles, so the HUD needs no textures, font files or extra pipeline.
/// Lower case is drawn as upper case.
/// </summary>
public static class Font
{
    // Five rows of three cells per glyph, '#' = filled.
    static readonly (char Char, string Rows)[] Table =
    [
        ('A', ".#.|#.#|###|#.#|#.#"), ('B', "##.|#.#|##.|#.#|##."), ('C', ".##|#..|#..|#..|.##"), ('D', "##.|#.#|#.#|#.#|##."),
        ('E', "###|#..|##.|#..|###"), ('F', "###|#..|##.|#..|#.."), ('G', ".##|#..|#.#|#.#|.##"), ('H', "#.#|#.#|###|#.#|#.#"),
        ('I', "###|.#.|.#.|.#.|###"), ('J', "..#|..#|..#|#.#|.#."), ('K', "#.#|#.#|##.|#.#|#.#"), ('L', "#..|#..|#..|#..|###"),
        ('M', "#.#|###|###|#.#|#.#"), ('N', "##.|#.#|#.#|#.#|#.#"), ('O', ".#.|#.#|#.#|#.#|.#."), ('P', "##.|#.#|##.|#..|#.."),
        ('Q', ".#.|#.#|#.#|##.|.##"), ('R', "##.|#.#|##.|#.#|#.#"), ('S', ".##|#..|.#.|..#|##."), ('T', "###|.#.|.#.|.#.|.#."),
        ('U', "#.#|#.#|#.#|#.#|###"), ('V', "#.#|#.#|#.#|#.#|.#."), ('W', "#.#|#.#|###|###|#.#"), ('X', "#.#|#.#|.#.|#.#|#.#"),
        ('Y', "#.#|#.#|.#.|.#.|.#."), ('Z', "###|..#|.#.|#..|###"),
        ('0', "###|#.#|#.#|#.#|###"), ('1', ".#.|##.|.#.|.#.|###"), ('2', "##.|..#|.#.|#..|###"), ('3', "##.|..#|.#.|..#|##."),
        ('4', "#.#|#.#|###|..#|..#"), ('5', "###|#..|##.|..#|##."), ('6', ".##|#..|###|#.#|###"), ('7', "###|..#|.#.|.#.|.#."),
        ('8', "###|#.#|###|#.#|###"), ('9', "###|#.#|###|..#|##."),
        ('$', ".##|##.|.#.|.##|##."), (',', "...|...|...|.#.|#.."), ('.', "...|...|...|...|.#."), (':', "...|.#.|...|.#.|..."),
        ('-', "...|...|###|...|..."), ('/', "..#|..#|.#.|#..|#.."), ('+', "...|.#.|###|.#.|..."), ('(', ".#.|#..|#..|#..|.#."),
        (')', ".#.|..#|..#|..#|.#."), ('!', ".#.|.#.|.#.|...|.#."), ('?', "##.|..#|.#.|...|.#."), ('%', "#.#|..#|.#.|#..|#.#"),
        ('\'', ".#.|.#.|...|...|..."), ('>', "#..|.#.|..#|.#.|#.."), ('<', "..#|.#.|#..|.#.|..#"), ('=', "...|###|...|###|..."),
        ('[', "##.|#..|#..|#..|##."), (']', ".##|..#|..#|..#|.##"), ('*', "...|#.#|.#.|#.#|..."),
    ];

    static readonly Dictionary<char, string> Glyphs = Build();

    static Dictionary<char, string> Build()
    {
        var d = new Dictionary<char, string>();
        foreach (var (c, rows) in Table)
        {
            var cells = rows.Replace("|", "");
            if (cells.Length != 15)
                throw new InvalidOperationException($"font glyph '{c}' has {cells.Length} cells, not 15");
            d[c] = cells;
        }
        return d;
    }

    /// <summary>Width of <paramref name="text"/> in pixels at <paramref name="px"/> pixels per font cell.</summary>
    public static float Measure(string text, float px) => text.Length == 0 ? 0 : (text.Length * 4 - 1) * px;

    public static float LineHeight(float px) => 7 * px;

    public static void Draw(MeshBatch batch, string text, float x, float y, float px, float3 color, int layer = 2)
    {
        foreach (var raw in text)
        {
            if (Glyphs.TryGetValue(char.ToUpperInvariant(raw), out var g))
            {
                // One rectangle per horizontal run of filled cells.
                for (var row = 0; row < 5; row++)
                {
                    var col = 0;
                    while (col < 3)
                    {
                        if (g[row * 3 + col] != '#')
                        {
                            col++;
                            continue;
                        }
                        var start = col;
                        while (col < 3 && g[row * 3 + col] == '#')
                            col++;
                        batch.Rect(x + start * px, y + row * px, (col - start) * px, px, color, layer);
                    }
                }
            }
            x += 4 * px;
        }
    }
}
