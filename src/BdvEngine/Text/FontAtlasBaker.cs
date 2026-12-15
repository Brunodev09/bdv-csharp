using System.Globalization;
using System.Text;
using StbTrueTypeSharp;

namespace BdvEngine;

/// <summary>File formats <see cref="FontAtlasBaker.Save"/> writes.</summary>
public enum AtlasFileFormat
{
    /// <summary>AngelCode BMFont text (<c>name_SIZE.fnt</c> + <c>name_SIZE.png</c> per size) — the
    /// format most engines and tools read. Coverage atlases.</summary>
    BmFontText,
    /// <summary>msdf-atlas-gen JSON (<c>name_SIZE.json</c> + <c>.png</c> per size) — float metrics, any
    /// encoding (bitmap = <c>softmask</c>, SDF = <c>sdf</c>, MSDF = <c>msdf</c>).</summary>
    MsdfAtlasGenJson,
}

/// <summary>
/// Bake glyph atlases from installed / TTF fonts, and write any <see cref="AtlasFontFace"/> to disk in a
/// standard format — so a font that only exists on the build machine (or only in a browser export)
/// ships as PNG + metrics.
/// <code>
/// var face = FontAtlasBaker.Bake("ui", Fonts.Get("Avenir Next", 600), new[] { 12f, 16f, 24f });          // coverage bitmaps
/// FontAtlasBaker.Save(face, "assets/fonts", "font_ui");               // font_ui_12.fnt/.png, font_ui_16…, font_ui_24…
/// var sdf = FontAtlasBaker.Bake("title", Fonts.Get("Georgia"), new[] { 48f }, encoding: GlyphEncoding.Sdf);
/// FontAtlasBaker.Save(sdf, "assets/fonts", "font_title", AtlasFileFormat.MsdfAtlasGenJson);
/// </code>
/// </summary>
public static class FontAtlasBaker
{
    /// <summary>Printable ASCII, Latin-1 and the usual typographic punctuation.</summary>
    public static readonly string DefaultCharset = BuildDefaultCharset();

    private static string BuildDefaultCharset()
    {
        var sb = new StringBuilder();
        for (int c = 32; c < 127; c++)
            sb.Append((char)c);
        for (int c = 160; c < 256; c++)
            sb.Append((char)c);
        sb.Append("–—‘’‚“”„†‡•…‰‹›€™−×÷←↑→↓");
        return sb.ToString();
    }

    /// <summary>Rasterise <paramref name="ttf"/> (a TTF/OTF <see cref="FontFace"/>) at each pixel size into
    /// an in-memory <see cref="AtlasFontFace"/> (registered under <paramref name="name"/> unless
    /// <paramref name="register"/> is false). <see cref="GlyphEncoding.Coverage"/> = anti-aliased
    /// bitmaps (or 1-bit with <paramref name="pixel"/>); <see cref="GlyphEncoding.Sdf"/> = signed distance
    /// fields with <paramref name="sdfPadding"/> px of reach.</summary>
    public static unsafe AtlasFontFace Bake(string name, FontFace ttf, IEnumerable<float> sizes, string? charset = null,
                                            GlyphEncoding encoding = GlyphEncoding.Coverage, bool pixel = false,
                                            int sdfPadding = 4, bool register = true, int pageWidth = 512)
    {
        var info = ttf.TtfInfo ?? throw new ArgumentException($"FontAtlasBaker.Bake: '{ttf.Name}' is not a TTF face.");
        if (encoding == GlyphEncoding.Msdf)
            throw new NotSupportedException("FontAtlasBaker: MSDF baking is not implemented (bake Sdf or Coverage; load MSDF made by msdf-atlas-gen).");
        charset ??= DefaultCharset;
        var cps = new List<int>();
        foreach (var r in charset.EnumerateRunes())
        if (!cps.Contains(r.Value))
            cps.Add(r.Value);
        var face = new AtlasFontFace(name, ttf.Family, ttf.Weight, ttf.Italic, encoding, ttf.Path);
        face.SetMetrics(ttf.Ascent / FontFace.BaseSize, -ttf.Descent / FontFace.BaseSize, ttf.LineGap / FontFace.BaseSize);
        float range = encoding == GlyphEncoding.Sdf ? 255f * sdfPadding / 128f : 0;

        foreach (float emPx in sizes.OrderBy(x => x))
        {
            float scale = StbTrueType.stbtt_ScaleForMappingEmToPixels(info, emPx);
            var size = face.AddSize(emPx, range);
            // rasterise every glyph first, then shelf-pack
            var bitmaps = new List<(int cp, byte[] px, int w, int h, int xo, int yo, float adv)>();
            foreach (int cp in cps)
            {
                int gi = StbTrueType.stbtt_FindGlyphIndex(info, cp);
                if (gi == 0 && cp != ' ')
                    continue;
                int adv, lsb;
                StbTrueType.stbtt_GetGlyphHMetrics(info, gi, &adv, &lsb);
                int w = 0, h = 0, xo = 0, yo = 0;
                byte* bmp = null;
                if (StbTrueType.stbtt_IsGlyphEmpty(info, gi) == 0)
                    bmp = encoding == GlyphEncoding.Sdf
                        ? StbTrueType.stbtt_GetGlyphSDF(info, scale, gi, sdfPadding, 128, 128f / sdfPadding, &w, &h, &xo, &yo)
                        : StbTrueType.stbtt_GetGlyphBitmap(info, scale, scale, gi, &w, &h, &xo, &yo);
                var px = new byte[Math.Max(0, w * h)];
                if (bmp != null)
                {
                    new ReadOnlySpan<byte>(bmp, w * h).CopyTo(px);
                    if (encoding == GlyphEncoding.Sdf)
                        StbTrueType.stbtt_FreeSDF(bmp, null);
                    else
                        StbTrueType.stbtt_FreeBitmap(bmp, null);
                    if (pixel)
                    for (int i = 0; i < px.Length; i++)
                        px[i] = px[i] >= 128 ? (byte)255 : (byte)0;
                }
                bitmaps.Add((cp, px, w, h, xo, yo, adv * scale));
            }
            // pack (tallest first packs tighter), pages of pageWidth × ≤ 4096
            var order = Enumerable.Range(0, bitmaps.Count).OrderByDescending(i => bitmaps[i].h).ToList();
            var placed = new (int page, int x, int y)[bitmaps.Count];
            int pages = 1, penX = 1, penY = 1, rowH = 0;
            var heights = new List<int> { 0 };
            foreach (int i in order)
            {
                var b = bitmaps[i];
                if (b.w == 0 || b.h == 0)
                {
                    placed[i] = (0, 0, 0);
                    continue;
                }
                if (penX + b.w + 1 > pageWidth)
                {
                    penX = 1;
                    penY += rowH + 1;
                    rowH = 0;
                }
                if (penY + b.h + 1 > 4096)
                {
                    pages++;
                    heights.Add(0);
                    penX = 1;
                    penY = 1;
                    rowH = 0;
                }
                placed[i] = (pages - 1, penX, penY);
                penX += b.w + 1;
                rowH = Math.Max(rowH, b.h);
                heights[pages - 1] = Math.Max(heights[pages - 1], penY + rowH + 1);
            }
            var pageObjs = new List<AtlasPage>();
            for (int p = 0; p < pages; p++)
            {
                int ph = 1;
                while (ph < heights[p])
                    ph *= 2;
                pageObjs.Add(new AtlasPage(pageWidth, Math.Max(ph, 8), new byte[pageWidth * Math.Max(ph, 8) * 4]));
            }
            for (int i = 0; i < bitmaps.Count; i++)
            {
                var b = bitmaps[i];
                var (p, x, y) = placed[i];
                var page = pageObjs[p];
                var dst = page.Rgba;
                for (int row = 0; row < b.h; row++)
                    for (int col = 0; col < b.w; col++)
                    {
                        byte v = b.px[row * b.w + col];
                        int o = ((y + row) * page.Width + x + col) * 4;
                        if (encoding == GlyphEncoding.Sdf)
                        {
                            dst[o] = dst[o + 1] = dst[o + 2] = v;
                            dst[o + 3] = 255;
                        }
                        else
                        {
                            dst[o] = dst[o + 1] = dst[o + 2] = 255;
                            dst[o + 3] = v;
                        }
                    }
                face.AddGlyph(size, b.cp, page, x, y, b.w, b.h, b.xo, b.yo, b.adv);
            }
            face.SealSize(size);
            // kerning (em), from the largest size's scale (identical in em for every size)
            if (face.KerningPairs == 0)
                foreach (int a in cps)
                    foreach (int c in cps)
                    {
                        int k = StbTrueType.stbtt_GetCodepointKernAdvance(info, a, c);
                        if (k != 0)
                            face.SetKerningEm(a, c, k * scale / emPx);
                    }
        }
        face.Pixel = pixel;
        if (register)
            Fonts.Register(name, face);
        return face;
    }

    /// <summary>
    /// A pixel font from glyph bitmaps written as rows of <c>#</c> (ink) and <c>.</c> — the way pixel fonts
    /// are usually designed in code. Glyphs sit on the bottom of a <paramref name="height"/>-px cell
    /// (baseline = cell bottom), advance = width + <paramref name="spacing"/>; unknown characters advance
    /// <paramref name="spaceAdvance"/> + spacing and draw nothing; with <paramref name="caseFallback"/>,
    /// lower-case letters reuse upper-case glyphs. Drawn with nearest filtering at whole-pixel multiples.
    /// <code>
    /// var tiny = FontAtlasBaker.FromBitmaps("tiny", 5, new Dictionary&lt;string, string[]&gt; {
    ///     ["0"] = new[] { "###", "#.#", "#.#", "#.#", "###" }, ["1"] = new[] { ".#.", "##.", ".#.", ".#.", "###" } });
    /// box.Css("font-family: tiny; font-size: 15px");   // ×3
    /// </code>
    /// </summary>
    public static AtlasFontFace FromBitmaps(string name, int height, IReadOnlyDictionary<string, string[]> glyphs, int spacing = 1,
                                            int spaceAdvance = 3, bool caseFallback = true, bool register = true)
    {
        var face = new AtlasFontFace(name, name, 400, false, GlyphEncoding.Coverage, "");
        face.SetMetrics(1, 0, 0);
        var size = face.AddSize(height);
        // pack into one page: rows of glyphs, 1 px apart
        const int pageW = 256;
        int x = 1, y = 1, rowH = 0;
        var places = new List<(int cp, string[] rows, int x, int y)>();
        foreach (var (key, rows) in glyphs)
        {
            if (string.IsNullOrEmpty(key) || rows.Length == 0)
                continue;
            int cp = char.ConvertToUtf32(key, 0);
            int w = rows.Max(r => r.Length);
            if (x + w + 1 > pageW)
            {
                x = 1;
                y += rowH + 1;
                rowH = 0;
            }
            places.Add((cp, rows, x, y));
            x += w + 1;
            rowH = Math.Max(rowH, rows.Length);
        }
        int pageH = 8;
        while (pageH < y + rowH + 1)
            pageH *= 2;
        var px = new byte[pageW * pageH * 4];
        foreach (var (cp, rows, gx, gy) in places)
            for (int r = 0; r < rows.Length; r++)
                for (int col = 0; col < rows[r].Length; col++)
                    if (rows[r][col] == '#')
                    {
                        int o = ((gy + r) * pageW + gx + col) * 4;
                        px[o] = px[o + 1] = px[o + 2] = px[o + 3] = 255;
                    }
        var page = new AtlasPage(pageW, pageH, px);
        var have = new HashSet<int>();
        foreach (var (cp, rows, gx, gy) in places)
        {
            int w = rows.Max(r => r.Length);
            face.AddGlyph(size, cp, page, gx, gy, w, rows.Length, 0, -rows.Length, w + spacing);
            have.Add(cp);
        }
        if (caseFallback)
            foreach (var (cp, rows, gx, gy) in places)
            {
                if (cp >= 0x10000)
                    continue;
                int lower = char.ToLowerInvariant((char)cp);
                if (lower == cp || have.Contains(lower))
                    continue;
                int w = rows.Max(r => r.Length);
                face.AddGlyph(size, lower, page, gx, gy, w, rows.Length, 0, -rows.Length, w + spacing);
            }
        if (!have.Contains(' '))
            face.SetAdvanceEm(' ', (spaceAdvance + spacing) / (float)height);
        face.SealSize(size);
        face.MissingAdvanceEm = (spaceAdvance + spacing) / (float)height;
        face.SystemFallbacks = false;
        face.Pixel = true;
        if (register)
            Fonts.Register(name, face);
        return face;
    }

    /// <summary>Write an atlas face to <paramref name="dir"/> as <c>baseName_SIZE.png</c> + metrics per size
    /// (multi-page sizes add <c>_pN</c>). Returns the metrics files written — each loads back with
    /// <see cref="Fonts.LoadAtlas(string, string)"/>. Works for baked faces and for any loaded atlas face
    /// (e.g. converting the multi-size JSON to standard BMFont).</summary>
    public static List<string> Save(AtlasFontFace face, string dir, string baseName, AtlasFileFormat format = AtlasFileFormat.BmFontText)
    {
        Directory.CreateDirectory(dir);
        var written = new List<string>();
        var inv = CultureInfo.InvariantCulture;
        foreach (var size in face.Sizes)
        {
            string sz = size.EmPx.ToString("0.##", inv);
            string stem = $"{baseName}_{sz}";
            var pageNames = new List<string>();
            for (int p = 0; p < size.Pages.Count; p++)
            {
                string png = size.Pages.Count == 1 ? $"{stem}.png" : $"{stem}_p{p}.png";
                PngWriter.SavePng(Path.Combine(dir, png), size.Pages[p].Width, size.Pages[p].Height, size.Pages[p].Rgba);
                pageNames.Add(png);
            }
            var cps = size.Codepoints.OrderBy(c => c).ToList();
            float em = size.EmPx;
            float asc = face.AscentEm * em, desc = face.DescentEm * em;
            string metricsPath;
            if (format == AtlasFileFormat.BmFontText)
            {
                if (face.Encoding != GlyphEncoding.Coverage)
                    Console.Error.WriteLine($"[fonts] {stem}.fnt: BMFont text can't declare a distance field; load it with AtlasLoadOptions.Encoding = {face.Encoding}, DistanceRange = {size.DistanceRange:0.##}");
                int baseLine = (int)MathF.Round(asc);
                int lineH = (int)MathF.Round(asc + desc + face.LineGap / FontFace.BaseSize * em);
                var sb = new StringBuilder();
                sb.Append($"info face=\"{face.Family}\" size={(int)MathF.Round(em)} bold={(face.Weight >= 600 ? 1 : 0)} italic={(face.Italic ? 1 : 0)} charset=\"\" unicode=1 stretchH=100 smooth={(face.Pixel ? 0 : 1)} aa=1 padding=0,0,0,0 spacing=1,1 outline=0\n");
                int sw = size.Pages.Count > 0 ? size.Pages[0].Width : 1, sh = size.Pages.Count > 0 ? size.Pages[0].Height : 1;
                sb.Append($"common lineHeight={lineH} base={baseLine} scaleW={sw} scaleH={sh} pages={size.Pages.Count} packed=0 alphaChnl=0 redChnl=4 greenChnl=4 blueChnl=4\n");
                for (int p = 0; p < pageNames.Count; p++)
                    sb.Append($"page id={p} file=\"{pageNames[p]}\"\n");
                sb.Append($"chars count={cps.Count}\n");
                foreach (int cp in cps)
                {
                    size.TryGetGlyph(cp, out var r);
                    float adv = face.TryAdvanceEm(cp, out var a) ? a * em : r.Advance;
                    sb.Append(string.Format(inv, "char id={0} x={1} y={2} width={3} height={4} xoffset={5} yoffset={6} xadvance={7} page={8} chnl=15\n",
                        cp, r.X, r.Y, r.W, r.H, (int)MathF.Round(r.OffsetX), (int)MathF.Round(r.OffsetY + baseLine), (int)MathF.Round(adv), r.Page));
                }
                var kerns = new List<(int, int, int)>();
                foreach (int a in cps)
                    foreach (int b in cps)
                    {
                        int k = (int)MathF.Round(face.KerningEm(a, b) * em);
                        if (k != 0)
                            kerns.Add((a, b, k));
                    }
                sb.Append($"kernings count={kerns.Count}\n");
                foreach (var (a, b, k) in kerns)
                    sb.Append($"kerning first={a} second={b} amount={k}\n");
                metricsPath = Path.Combine(dir, stem + ".fnt");
                File.WriteAllText(metricsPath, sb.ToString());
            }
            else
            {
                if (size.Pages.Count > 1)
                    throw new NotSupportedException("msdf-atlas-gen JSON holds one page; use BmFontText for multi-page sizes.");
                string type = face.Encoding switch
                {
                    GlyphEncoding.Sdf => "sdf",
                    GlyphEncoding.Msdf => "msdf",
                    _ => "softmask"
                };
                int aw = size.Pages[0].Width, ah = size.Pages[0].Height;
                var sb = new StringBuilder();
                string F(float v) => v.ToString("0.######", inv);
                sb.Append("{\"atlas\":{\"type\":\"").Append(type).Append("\",\"distanceRange\":").Append(F(size.DistanceRange > 0 ? size.DistanceRange : 1))
                  .Append(",\"size\":").Append(F(em)).Append(",\"width\":").Append(aw).Append(",\"height\":").Append(ah)
                  .Append(",\"yOrigin\":\"top\",\"image\":\"").Append(pageNames[0]).Append("\"},");
                float lh = (face.AscentEm + face.DescentEm) + face.LineGap / FontFace.BaseSize;
                sb.Append("\"name\":\"").Append(face.Family.Replace("\"", "")).Append("\",");
                sb.Append("\"metrics\":{\"emSize\":1,\"lineHeight\":").Append(F(lh)).Append(",\"ascender\":").Append(F(face.AscentEm))
                  .Append(",\"descender\":").Append(F(-face.DescentEm)).Append("},\"glyphs\":[");
                bool first = true;
                foreach (int cp in cps)
                {
                    size.TryGetGlyph(cp, out var r);
                    float adv = face.TryAdvanceEm(cp, out var a) ? a : r.Advance / em;
                    if (!first)
                        sb.Append(',');
                    first = false;
                    sb.Append("{\"unicode\":").Append(cp).Append(",\"advance\":").Append(F(adv));
                    if (r.W > 0 && r.H > 0)
                    {
                        float l = r.OffsetX / em, t = -r.OffsetY / em, rr = (r.OffsetX + r.W) / em, b = -(r.OffsetY + r.H) / em;
                        sb.Append(",\"planeBounds\":{\"left\":").Append(F(l)).Append(",\"bottom\":").Append(F(b)).Append(",\"right\":").Append(F(rr)).Append(",\"top\":").Append(F(t)).Append('}');
                        sb.Append(",\"atlasBounds\":{\"left\":").Append(r.X).Append(",\"bottom\":").Append(r.Y + r.H).Append(",\"right\":").Append(r.X + r.W).Append(",\"top\":").Append(r.Y).Append('}');
                    }
                    sb.Append('}');
                }
                sb.Append("],\"kerning\":[");
                first = true;
                foreach (int a in cps)
                    foreach (int b in cps)
                    {
                        float k = face.KerningEm(a, b);
                        if (k == 0)
                            continue;
                        if (!first)
                            sb.Append(',');
                        first = false;
                        sb.Append("{\"unicode1\":").Append(a).Append(",\"unicode2\":").Append(b).Append(",\"advance\":").Append(F(k)).Append('}');
                    }
                sb.Append("]}");
                metricsPath = Path.Combine(dir, stem + ".json");
                File.WriteAllText(metricsPath, sb.ToString());
            }
            written.Add(metricsPath);
        }
        return written;
    }
}
