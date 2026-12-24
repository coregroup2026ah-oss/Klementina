using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Klementina
{
    /// Writes a .docx straight from the blocks PdfText read out of a PDF — no Word needed. Keeps the text with its
    /// fonts, sizes, colours, bold/italic; headings, bullet lists and tables; pictures in their place; shaded
    /// paragraphs and cells; a page colour and full-page background pictures; right-to-left paragraphs for Arabic.
    static class DocxWriter
    {
        const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        class Media { public string Id, Name, Source; }

        // pictures and drawing ids of the document being written (runs inside tables add pictures too)
        [ThreadStatic] static List<Media> curMedia;
        [ThreadStatic] static int curDocPr;

        /// With exact pages (and their text-free backgrounds) a page is written as an exact copy: the background
        /// carries every line, box and picture, and each text line sits on top exactly where it was, still editable.
        /// Pages without them (scans) use the reflowed blocks.
        public static void Write(List<PdfText.Page> pages, string dest, List<PdfText.ExactPage> exact = null, List<string> backgrounds = null)
        {
            var media = new List<Media>();
            var first = pages.FirstOrDefault(p => !p.Ocr) ?? pages.FirstOrDefault() ?? new PdfText.Page();
            var allRuns = pages.SelectMany(p => PdfText.Flatten(p.Blocks)).SelectMany(b => b.Kind == PdfText.Kind.Row ? b.CellRuns.SelectMany(c => c) : b.Runs).ToList();
            if (exact != null)
            {
                foreach (var l in exact.Where(e => e != null).SelectMany(e => e.Lines)) l.Runs = MergeRuns(l.Runs);
                allRuns.AddRange(exact.Where(e => e != null).SelectMany(e => e.Lines).SelectMany(l => l.Runs));
            }
            SubstituteFonts(allRuns, exact == null ? null : exact.Where(e => e != null).SelectMany(e => e.Lines).ToList());
            string bodyFont = allRuns.Where(r => !string.IsNullOrEmpty(r.Font)).GroupBy(r => r.Font).OrderByDescending(g => g.Sum(r => r.Text.Length)).Select(g => g.Key).FirstOrDefault() ?? "Segoe UI";
            double bodySize = allRuns.GroupBy(r => r.Size).OrderByDescending(g => g.Sum(r => r.Text.Length)).Select(g => g.Key).FirstOrDefault();
            if (bodySize < 6 || bodySize > 30) bodySize = 11;
            bool docRtl = pages.SelectMany(p => PdfText.Flatten(p.Blocks)).Count(b => b.Rtl) * 2 > Math.Max(1, pages.SelectMany(p => PdfText.Flatten(p.Blocks)).Count(b => b.Kind != PdfText.Kind.Image));
            // one set of margins for the whole document: the narrowest found on any page
            var real = pages.Where(p => !p.Ocr).ToList();
            if (real.Count > 0) { first.Left = real.Min(p => p.Left); first.Right = real.Min(p => p.Right); first.TopMargin = real.Min(p => p.TopMargin); }
            double contentWidth = first.Width - first.Left - first.Right;
            double boxL = first.X0 + first.Left, boxR = first.X0 + first.Width - first.Right;
            curMedia = media;
            curDocPr = 0;

            // every page is its own section (its own size), so pages never run into each other
            var body = new StringBuilder();
            string lastSect = null;
            for (int pi = 0; pi < pages.Count; pi++)
            {
                var page = pages[pi];
                var ex = exact != null && pi < exact.Count ? exact[pi] : null;
                string bg = backgrounds != null && pi < backgrounds.Count ? backgrounds[pi] : null;
                string sect;
                if (ex != null && ex.HasText && bg != null && File.Exists(bg))
                {
                    body.Append(ExactPageXml(ex, bg, bodyFont, bodySize));
                    sect = SectPr(ex.Width, ex.Height, ExactTop, 0, 0, 0, docRtl);
                }
                else
                {
                    bool breakBefore = false;
                    string anchor = null;
                    if (!string.IsNullOrEmpty(page.BackgroundImage) && File.Exists(page.BackgroundImage))
                    {
                        var m = AddMedia(media, page.BackgroundImage);
                        var rc = page.BackgroundRect;
                        anchor = AnchorXml(m, ++curDocPr, Emu(rc.X - page.X0), Emu(page.Y0 + page.Height - rc.Bottom), Emu(rc.Width), Emu(rc.Height));
                    }
                    if (page.Blocks.Count == 0) body.Append(Paragraph(Ppr(null, false, false, null, -1, 0, false), anchor != null ? "<w:r>" + anchor + "</w:r>" : ""));
                    else body.Append(RenderBlocks(page.Blocks, contentWidth, boxL, boxR, docRtl, bodyFont, bodySize, ref breakBefore, ref anchor));
                    sect = SectPr(page.Width, page.Height, first.TopMargin, first.Right, Math.Max(36, first.TopMargin * 0.8), first.Left, docRtl);
                }
                if (pi < pages.Count - 1) body.Append("<w:p><w:pPr><w:spacing w:before=\"0\" w:after=\"0\" w:line=\"20\" w:lineRule=\"exact\"/>" + sect + "</w:pPr></w:p>");
                else lastSect = sect;
            }

            // page colour: from the first page that has one
            var colored = pages.FirstOrDefault(p => p.Background >= 0);
            string background = colored != null ? "<w:background w:color=\"" + Hex(colored.Background) + "\"/>" : "";

            var doc = new StringBuilder();
            doc.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            doc.Append("<w:document xmlns:w=\"" + W + "\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"" +
                       " xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\"" +
                       " xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"" +
                       " xmlns:pic=\"http://schemas.openxmlformats.org/drawingml/2006/picture\">");
            doc.Append(background).Append("<w:body>").Append(body);
            doc.Append(lastSect ?? SectPr(first.Width, first.Height, first.TopMargin, first.Right, Math.Max(36, first.TopMargin * 0.8), first.Left, docRtl));
            doc.Append("</w:body></w:document>");

            if (File.Exists(dest)) File.Delete(dest);
            using (var zip = ZipFile.Open(dest, ZipArchiveMode.Create))
            {
                Entry(zip, "[Content_Types].xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                    "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                    "<Default Extension=\"png\" ContentType=\"image/png\"/><Default Extension=\"jpg\" ContentType=\"image/jpeg\"/>" +
                    "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                    "<Override PartName=\"/word/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml\"/>" +
                    "<Override PartName=\"/word/settings.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml\"/>" +
                    "<Override PartName=\"/word/numbering.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml\"/>" +
                    "</Types>");
                Entry(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
                var rels = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rIdStyles\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                    "<Relationship Id=\"rIdSettings\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings\" Target=\"settings.xml\"/>" +
                    "<Relationship Id=\"rIdNumbering\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering\" Target=\"numbering.xml\"/>");
                foreach (var m in media)
                {
                    rels.Append("<Relationship Id=\"" + m.Id + "\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"media/" + m.Name + "\"/>");
                    zip.CreateEntryFromFile(m.Source, "word/media/" + m.Name);
                }
                rels.Append("</Relationships>");
                Entry(zip, "word/_rels/document.xml.rels", rels.ToString());
                Entry(zip, "word/document.xml", doc.ToString());
                Entry(zip, "word/styles.xml", Styles(bodyFont, bodySize, docRtl));
                Entry(zip, "word/settings.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:settings xmlns:w=\"" + W + "\">" +
                    // open in Print Layout even when Word is set to Draft/Web view, which ignore page positions
                    "<w:view w:val=\"print\"/><w:zoom w:percent=\"100\"/>" +
                    // no red/blue proofing squiggles over a copied document
                    "<w:hideSpellingErrors/><w:hideGrammaticalErrors/>" +
                    (colored != null ? "<w:displayBackgroundShape/>" : "") + "<w:defaultTabStop w:val=\"720\"/><w:compat><w:compatSetting w:name=\"compatibilityMode\" w:uri=\"http://schemas.microsoft.com/office/word\" w:val=\"15\"/></w:compat></w:settings>");
                Entry(zip, "word/numbering.xml", Numbering(docRtl));
            }
        }

        static string SectPr(double w, double h, double top, double right, double bottom, double left, bool rtl)
        {
            return "<w:sectPr><w:pgSz w:w=\"" + Tw(w) + "\" w:h=\"" + Tw(h) + "\"" + (w > h ? " w:orient=\"landscape\"" : "") + "/>" +
                   "<w:pgMar w:top=\"" + Tw(top) + "\" w:right=\"" + Tw(right) + "\" w:bottom=\"" + Tw(bottom) + "\" w:left=\"" + Tw(left) +
                   "\" w:header=\"0\" w:footer=\"0\" w:gutter=\"0\"/>" + (rtl ? "<w:bidi/>" : "") + "</w:sectPr>";
        }

        /// Top margin of an exact page; the rows are placed from here down with measured spacing.
        const double ExactTop = 0;   // the page starts at its very top, so the background needs no offset (Word ignores negative ones)

        /// An exact copy of a page, built from ordinary lines so it looks right in every view and program: the
        /// text-free rendering sits behind the page (anchored to its first line), then each row of text follows with
        /// exactly the spacing that puts it back on its original baseline. A row holding one piece is a paragraph
        /// indented to its original edge; a row with several pieces side by side (a title on the right, a date on the
        /// left) is an invisible one-row table with a cell per piece.
        static string ExactPageXml(PdfText.ExactPage p, string background, string bodyFont, double bodySize)
        {
            var sb = new StringBuilder();
            var m = AddMedia(curMedia, background);
            sb.Append("<w:p><w:pPr><w:spacing w:before=\"0\" w:after=\"0\" w:line=\"20\" w:lineRule=\"exact\"/></w:pPr><w:r>")
              .Append(AnchorXml(m, ++curDocPr, 0, 0, Emu(p.Width), Emu(p.Height), "paragraph")).Append("</w:r></w:p>");
            double y = ExactTop + 1;      // where the next row starts, in points from the top of the page

            // rows: pieces on (about) the same baseline that don't overlap each other
            var rows = new List<List<PdfText.ExactLine>>();
            foreach (var l in p.Lines.OrderByDescending(l => l.Baseline).ThenBy(l => l.Left))
            {
                var row = rows.Count > 0 ? rows[rows.Count - 1] : null;
                if (row != null && Math.Abs(row[0].Baseline - l.Baseline) < Math.Min(row[0].Size, l.Size) * 0.5
                    && !row.Any(o => o.Left < l.Right + 2 && l.Left < o.Right + 2))
                    row.Add(l);
                else rows.Add(new List<PdfText.ExactLine> { l });
            }
            for (int ri = 0; ri < rows.Count; ri++)
            {
                int bandEnd;
                var columns = Band(rows, ri, out bandEnd);
                if (columns != null)
                {
                    sb.Append(BandXml(p, columns, bandEnd + 1 < rows.Count ? rows[bandEnd + 1] : null, ref y, bodyFont, bodySize));
                    ri = bandEnd;
                    continue;
                }
                var row = rows[ri];
                var main = row.OrderByDescending(l => l.Size).First();
                double size = row.Max(l => l.Size);
                double baseFromTop = p.Y0 + p.Height - main.Baseline;
                // the line is as tall as the distance to the next row (never taller than 1.3× the size), so rows
                // never push each other down and the page doesn't drift
                double lineH = Math.Max(4, size * 1.3);
                if (ri + 1 < rows.Count)
                {
                    double pitch = (p.Y0 + p.Height - rows[ri + 1].OrderByDescending(l => l.Size).First().Baseline) - baseFromTop;
                    if (pitch > 0 && pitch < lineH) lineH = Math.Max(size * 1.05, pitch);
                }
                var mainRun = main.Runs.FirstOrDefault(r => r.Image == null && !string.IsNullOrEmpty(r.Text));
                double share = AscentShare(mainRun == null || string.IsNullOrEmpty(mainRun.Font) ? bodyFont : mainRun.Font);
                // a row close under the previous one gets a shorter line, so its top doesn't collide with that row
                // and push the text below its baseline (and off its underline)
                double room = (baseFromTop - y) / share;
                if (room < lineH) lineH = Math.Max(size * 0.95, room);
                double top = baseFromTop - lineH * share;
                double gap = Math.Max(0, top - y);
                double rowPad = 0;
                if (row.Count == 1)
                {
                    sb.Append(PiecePara(row[0], p.X0, p.X0 + p.Width, gap, lineH, bodyFont, bodySize));
                }
                else
                {
                    if (gap >= 0.5)
                        sb.Append("<w:p><w:pPr><w:spacing w:before=\"0\" w:after=\"0\" w:line=\"" + Math.Max(1, Tw(gap)) + "\" w:lineRule=\"exact\"/></w:pPr></w:p>");
                    var pieces = row.OrderBy(l => l.Left).ToList();
                    var edges = new List<double> { p.X0 };
                    for (int i = 0; i + 1 < pieces.Count; i++) edges.Add((pieces[i].Right + pieces[i + 1].Left) / 2);
                    edges.Add(p.X0 + p.Width);
                    var widths = new List<int>();
                    for (int i = 0; i < pieces.Count; i++) widths.Add(Math.Max(1, Tw(edges[i + 1] - edges[i])));
                    sb.Append(HiddenTable(widths));
                    // Word clips a cell's text to the cell, and marks that hang deep below the line (the dots under a
                    // final ي in Kufi fonts) fall just outside it; so the row gets room below the text, as much as the
                    // space before the next row allows, and that room is taken off the next row's gap
                    double pad = size * 0.4;
                    if (ri + 1 < rows.Count)
                    {
                        var next = rows[ri + 1].OrderByDescending(l => l.Size).First();
                        double nextTop = (p.Y0 + p.Height - next.Baseline) - rows[ri + 1].Max(l => l.Size) * 1.05 * share;
                        pad = Math.Max(0, Math.Min(pad, nextTop - (top + lineH)));
                    }
                    rowPad = pad;
                    sb.Append("<w:tr><w:trPr><w:trHeight w:val=\"" + Tw(lineH + pad) + "\" w:hRule=\"exact\"/></w:trPr>");
                    for (int i = 0; i < pieces.Count; i++)
                        sb.Append("<w:tc><w:tcPr><w:tcW w:w=\"" + widths[i] + "\" w:type=\"dxa\"/></w:tcPr>")
                          .Append(PiecePara(pieces[i], edges[i], edges[i + 1], 0, lineH, bodyFont, bodySize)).Append("</w:tc>");
                    sb.Append("</w:tr></w:tbl>");
                }
                y = Math.Max(y, top) + lineH + rowPad;
            }
            return sb.ToString();
        }

        static PdfText.ExactLine Biggest(List<PdfText.ExactLine> row) { return row.OrderByDescending(l => l.Size).First(); }

        /// Rows that stand closer than a line is tall but next to each other, not on top (a form's header: the course on
        /// the right, the logo's captions in the middle, the student's name on the left, each with its own spacing).
        /// Written one below the other they push each other down, off their underlines. Gives those rows as columns, each
        /// with its lines from the top; null when the row at start has no such neighbour.
        static List<List<PdfText.ExactLine>> Band(List<List<PdfText.ExactLine>> rows, int start, out int end)
        {
            end = start;
            // side by side but not on quite the same baseline
            var best = rows[start].Count > 1 && rows[start].Max(l => l.Baseline) - rows[start].Min(l => l.Baseline) > 0.6
                ? rows[start].OrderBy(l => l.Left).Select(l => new List<PdfText.ExactLine> { l }).ToList() : null;
            while (end + 1 < rows.Count && rows[end].Min(l => l.Baseline) - rows[end + 1].Max(l => l.Baseline) < Biggest(rows[end + 1]).Size)
            {
                var columns = new List<List<PdfText.ExactLine>>();
                double right = double.MinValue;
                foreach (var l in rows.Skip(start).Take(end + 2 - start).SelectMany(r => r).OrderBy(l => l.Left))
                {
                    if (l.Left > right + 1) columns.Add(new List<PdfText.ExactLine>());
                    columns[columns.Count - 1].Add(l);
                    right = Math.Max(right, l.Right);
                }
                int s = start, n = end + 2 - start;
                if (columns.Count < 2 || columns.Any(c => rows.Skip(s).Take(n).Any(r => r.Count(c.Contains) > 1))) break;
                best = columns.Select(c => c.OrderByDescending(l => l.Baseline).ToList()).ToList();
                end++;
            }
            return best;
        }

        /// Such rows as one invisible table row: a cell per column, its lines at their own heights.
        static string BandXml(PdfText.ExactPage p, List<List<PdfText.ExactLine>> columns, List<PdfText.ExactLine> next, ref double y, string bodyFont, double bodySize)
        {
            double start = y, below = next == null ? double.MaxValue : p.Y0 + p.Height - next.Max(l => l.Baseline);
            var tops = new List<List<double>>();
            var heights = new List<List<double>>();
            double bandTop = double.MaxValue, bandEnd = 0;
            foreach (var col in columns)
            {
                double at = start;
                var ct = new List<double>(); var ch = new List<double>();
                for (int i = 0; i < col.Count; i++)
                {
                    var l = col[i];
                    double b = p.Y0 + p.Height - l.Baseline, lineH = Math.Max(4, l.Size * 1.3);
                    double pitch = (i + 1 < col.Count ? p.Y0 + p.Height - col[i + 1].Baseline : below) - b;
                    if (pitch > 0 && pitch < lineH) lineH = Math.Max(l.Size * 1.05, pitch);
                    var run = l.Runs.FirstOrDefault(r => r.Image == null && !string.IsNullOrEmpty(r.Text));
                    double share = AscentShare(run == null || string.IsNullOrEmpty(run.Font) ? bodyFont : run.Font);
                    double room = (b - at) / share;
                    if (room < lineH) lineH = Math.Max(l.Size * 0.95, room);
                    double top = Math.Max(at, b - lineH * share);
                    ct.Add(top); ch.Add(lineH);
                    at = top + lineH;
                }
                tops.Add(ct); heights.Add(ch);
                bandTop = Math.Min(bandTop, ct[0]); bandEnd = Math.Max(bandEnd, at);
            }
            // room for marks that hang below the last line, as far as the next row allows
            double pad = next == null ? 4 : Math.Max(0, Math.Min(4, below - Biggest(next).Size * 0.85 - bandEnd));
            var sb = new StringBuilder();
            if (bandTop - start >= 0.5)
                sb.Append("<w:p><w:pPr><w:spacing w:before=\"0\" w:after=\"0\" w:line=\"" + Math.Max(1, Tw(bandTop - start)) + "\" w:lineRule=\"exact\"/></w:pPr></w:p>");
            var edges = new List<double> { p.X0 };
            for (int i = 0; i + 1 < columns.Count; i++) edges.Add((columns[i].Max(l => l.Right) + columns[i + 1].Min(l => l.Left)) / 2);
            edges.Add(p.X0 + p.Width);
            var widths = new List<int>();
            for (int i = 0; i < columns.Count; i++) widths.Add(Math.Max(1, Tw(edges[i + 1] - edges[i])));
            sb.Append(HiddenTable(widths)).Append("<w:tr><w:trPr><w:trHeight w:val=\"" + Tw(bandEnd + pad - bandTop) + "\" w:hRule=\"exact\"/></w:trPr>");
            for (int i = 0; i < columns.Count; i++)
            {
                sb.Append("<w:tc><w:tcPr><w:tcW w:w=\"" + widths[i] + "\" w:type=\"dxa\"/></w:tcPr>");
                double at = bandTop;
                for (int k = 0; k < columns[i].Count; k++)
                {
                    sb.Append(PiecePara(columns[i][k], edges[i], edges[i + 1], Math.Max(0, tops[i][k] - at), heights[i][k], bodyFont, bodySize));
                    at = tops[i][k] + heights[i][k];
                }
                sb.Append("</w:tc>");
            }
            y = bandEnd + pad;
            return sb.Append("</w:tr></w:tbl>").ToString();
        }

        /// The start of a table without borders or padding, up to its first row.
        static string HiddenTable(List<int> widths)
        {
            var sb = new StringBuilder("<w:tbl><w:tblPr><w:tblW w:w=\"" + widths.Sum() + "\" w:type=\"dxa\"/><w:tblInd w:w=\"0\" w:type=\"dxa\"/><w:tblLayout w:type=\"fixed\"/><w:tblBorders>");
            foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" }) sb.Append("<w:" + side + " w:val=\"nil\"/>");
            sb.Append("</w:tblBorders><w:tblCellMar><w:top w:w=\"0\" w:type=\"dxa\"/><w:left w:w=\"0\" w:type=\"dxa\"/><w:bottom w:w=\"0\" w:type=\"dxa\"/><w:right w:w=\"0\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
            foreach (int w in widths) sb.Append("<w:gridCol w:w=\"" + w + "\"/>");
            return sb.Append("</w:tblGrid>").ToString();
        }

        /// One piece of text as a paragraph between two horizontal limits (page edges or a table cell): indented so
        /// its reading-start edge lands where the PDF had it — the right edge for Arabic, the left edge otherwise.
        static string PiecePara(PdfText.ExactLine l, double from, double to, double before, double lineH, string bodyFont, double bodySize)
        {
            var sb = new StringBuilder("<w:p><w:pPr>");
            if (l.Rtl) sb.Append("<w:bidi/>");
            sb.Append("<w:spacing w:before=\"" + Tw(before) + "\" w:after=\"0\" w:line=\"" + Tw(lineH) + "\" w:lineRule=\"exact\"/>");
            // in a right-to-left paragraph Word reads w:left as the start side, which is the right
            // (Word starts Arabic lines about 1 pt further out than the indent says; measured, so take it back)
            if (l.Rtl) sb.Append("<w:ind w:left=\"" + Tw(Math.Max(0, to - l.Right + RtlStartShift)) + "\" w:right=\"0\"/>");
            else sb.Append("<w:ind w:left=\"" + Tw(Math.Max(0, l.Left - from)) + "\" w:right=\"0\"/>");
            sb.Append("</w:pPr>");
            // Word draws the text in its own fonts, a little wider or narrower than the PDF did; the line keeps its
            // original width, so it stays on its underline, dots and cell borders: first with a letter scale, then the
            // small rest goes into the spaces, each as wide as the gap it stands for, so every word starts where it
            // was. (Word's own "fit text" cuts the last letter of each piece off its word: "الثاني" came out with a
            // lone ي.)
            int[] spacing;
            int scale = FitLine(l, bodyFont, out spacing);
            int at = 0;
            foreach (var r in l.Runs)
            {
                if (spacing == null || r.Image != null || string.IsNullOrEmpty(r.Text)) { sb.Append(RunXml(r, bodyFont, bodySize, scale)); continue; }
                foreach (System.Text.RegularExpressions.Match m in SpaceOrWord.Matches(r.Text))
                    sb.Append(RunXml(Piece(r, m.Value), bodyFont, bodySize, scale, m.Value == " " ? spacing[at++] : 0));
            }
            return sb.Append("</w:p>").ToString();
        }

        static readonly System.Text.RegularExpressions.Regex SpaceOrWord = new System.Text.RegularExpressions.Regex("[ ]|[^ ]+");
        internal static readonly System.Text.RegularExpressions.Regex LtrPiece = new System.Text.RegularExpressions.Regex(
            @"[0-9A-Za-z\u00C0-\u024F\u0660-\u0669\u06F0-\u06F9]+(?:[.,/:\-][0-9A-Za-z\u00C0-\u024F\u0660-\u0669\u06F0-\u06F9]+)*[.:\-]?");
        static PdfText.Run Piece(PdfText.Run r, string text)
        {
            return new PdfText.Run { Text = text, Font = r.Font, Size = r.Size, Bold = r.Bold, Italic = r.Italic, Color = r.Color, Rise = r.Rise, Dir = r.Dir };
        }

        /// One line's runs with the needless splits taken out. A PDF often draws punctuation (":", «», brackets) in
        /// another font than the words around it, and breaks a word where a mark like a shadda sits; as separate
        /// runs Word can no longer join the Arabic letters across them, and each gets its own width fitting, which
        /// opens gaps inside words. Punctuation takes the font of the text next to it, then runs that look the same
        /// become one.
        internal static List<PdfText.Run> MergeRuns(List<PdfText.Run> runs)
        {
            if (runs == null || runs.Count < 2) return runs;
            var list = runs.Select(r => r.Image != null ? r : Piece(r, r.Text)).ToList();
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i];
                // a letter with a shadda or another mark is drawn a little off the line; inside Arabic words that is
                // never a raised or lowered (x², footnote) piece, and lowering it cuts the word in two
                if (r.Image == null && r.Rise != 0 && r.Text != null && r.Text.Any(IsRtlChar) && !r.Text.Any(char.IsDigit)) r.Rise = 0;
                if (r.Image != null || string.IsNullOrEmpty(r.Text) || r.Text.Any(char.IsLetterOrDigit)) continue;
                PdfText.Run near = null;
                for (int j = i - 1; j >= 0 && near == null; j--) if (IsWords(list[j])) near = list[j];
                for (int j = i + 1; j < list.Count && near == null; j++) if (IsWords(list[j])) near = list[j];
                if (near != null && Math.Abs(near.Size - r.Size) < 0.6) { r.Font = near.Font; r.Size = near.Size; }
            }
            var merged = new List<PdfText.Run>();
            foreach (var r in list)
            {
                var last = merged.Count > 0 ? merged[merged.Count - 1] : null;
                if (last != null && last.Image == null && r.Image == null && last.Font == r.Font && Math.Abs(last.Size - r.Size) < 0.01 &&
                    last.Bold == r.Bold && last.Italic == r.Italic && last.Color == r.Color && Math.Abs(last.Rise - r.Rise) < 0.01 && last.Dir == r.Dir)
                    last.Text += r.Text;
                else merged.Add(r);
            }
            return merged;
        }

        static bool IsWords(PdfText.Run r) { return r.Image == null && !string.IsNullOrEmpty(r.Text) && r.Text.Any(char.IsLetterOrDigit); }

        /// Word can only draw a font that is installed; the PDF carries its own copy, which Word can't use. Measuring
        /// and writing a missing font's name makes Word fall back to something of a quite different width, which the
        /// width fitting then answers by stretching the letters (up to 140%) and squeezing them back with gaps. So a
        /// missing font is replaced by the closest installed one, and the line is measured in the font Word will draw.
        static void SubstituteFonts(List<PdfText.Run> runs, List<PdfText.ExactLine> lines)
        {
            var arabicFamilies = new HashSet<string>(runs.Where(r => !string.IsNullOrEmpty(r.Font) && r.Text != null && r.Text.Any(IsRtlChar)).Select(r => r.Font));
            var map = new Dictionary<string, string>();
            foreach (var r in runs)
            {
                if (string.IsNullOrEmpty(r.Font)) continue;
                string to;
                if (!map.TryGetValue(r.Font, out to)) map[r.Font] = to = SubstituteFont(r.Font, arabicFamilies.Contains(r.Font), lines);
                r.Font = to;
            }
        }

        [ThreadStatic] static HashSet<string> installed;

        internal static bool IsInstalled(string family)
        {
            if (installed == null)
            {
                installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try { using (var fc = new System.Drawing.Text.InstalledFontCollection()) foreach (var f in fc.Families) installed.Add(f.Name); }
                catch { }
            }
            return installed.Count == 0 || installed.Contains(family);
        }

        /// The installed font whose width comes closest to the PDF's for the lines written in this family (measured
        /// on the page's own text), so the letters need the least stretching or squeezing; null without such lines.
        static string ClosestWidth(string family, string[] candidates, List<PdfText.ExactLine> lines)
        {
            if (lines == null) return null;
            var own = lines.Where(l => l.Right - l.Left > 20 && l.Runs.All(r => r.Image == null && r.Font == family)).Take(60).ToList();
            if (own.Count < 2) return null;
            string best = null; double bestErr = double.MaxValue;
            foreach (var c in candidates.Where(IsInstalled))
            {
                var ks = own.Select(l =>
                {
                    double w = l.Runs.Sum(r => { var cp = Piece(r, r.Text); cp.Font = c; return WordPt(cp, c, l.Rtl); });
                    return w > 0 ? (l.Right - l.Left) / w : 1;
                }).OrderBy(k => k).ToList();
                double err = Math.Abs(Math.Log(ks[ks.Count / 2]));
                if (err < bestErr) { bestErr = err; best = c; }
            }
            return best;
        }

        internal static string SubstituteFont(string family, bool arabic, List<PdfText.ExactLine> lines = null)
        {
            if (string.IsNullOrEmpty(family) || IsInstalled(family)) return family;
            string n = family.ToLowerInvariant();
            arabic = arabic || new[] { "arab", "kufi", "naskh", "urdu", "farsi", "persian", "nastaliq" }.Any(n.Contains);
            Func<string[], string> first = names => names.FirstOrDefault(IsInstalled);
            string pick = null;
            if (n.Contains("mono") || n.Contains("courier") || n.Contains("consol") || n.Contains("code")) pick = first(new[] { "Courier New", "Consolas" });
            else if (arabic && (n.Contains("naskh") || n.Contains("amiri") || n.Contains("scheherazade") || n.Contains("lateef") || n.Contains("traditional")))
            {
                var naskh = new[] { "Traditional Arabic", "Simplified Arabic", "Sakkal Majalla", "Arabic Typesetting", "Times New Roman" };
                pick = ClosestWidth(family, naskh, lines) ?? first(naskh);
            }
            else if (arabic)
            {
                var sans = new[] { "Segoe UI", "Dubai", "Tahoma", "Arial" };
                pick = ClosestWidth(family, sans, lines) ?? first(sans);
            }
            else if ((n.Contains("serif") && !n.Contains("sans")) || n.Contains("times") || n.Contains("tinos") || n.Contains("georgia") || n.Contains("garamond") || n.Contains("roman"))
                pick = first(new[] { "Times New Roman", "Georgia" });
            else pick = first(new[] { "Arial", "Segoe UI" });
            return pick ?? family;
        }

        const double RtlStartShift = 1.0;

        [ThreadStatic] static Dictionary<string, System.Drawing.Font> measureFonts;

        /// Fonts for measuring, made once per family/size/style (a page measures hundreds of runs in a few fonts).
        static System.Drawing.Font MeasureFont(string family, float size, System.Drawing.FontStyle style)
        {
            if (measureFonts == null) measureFonts = new Dictionary<string, System.Drawing.Font>();
            string key = family + "|" + size.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "|" + (int)style;
            System.Drawing.Font f;
            if (!measureFonts.TryGetValue(key, out f))
            {
                if (measureFonts.Count > 64) { foreach (var old in measureFonts.Values) old.Dispose(); measureFonts.Clear(); }
                f = new System.Drawing.Font(family, size, style, System.Drawing.GraphicsUnit.Point);
                measureFonts[key] = f;
            }
            return f;
        }

        [ThreadStatic] static System.Drawing.Bitmap measureBmp;
        [ThreadStatic] static System.Drawing.Graphics measureG;

        /// How to make Word's rendering of a line as wide as the PDF's: a letter scale (percent), and for every space in
        /// it what to add to its width (twentieths of a point; null when there is nothing to add). A small difference
        /// goes into the spaces alone, so the letters keep their shape.
        internal static int FitLine(PdfText.ExactLine l, string bodyFont, out int[] spacing)
        {
            spacing = null;
            try
            {
                double target = l.Right - l.Left;
                if (target < 6 || l.Runs.Any(r => r.Image != null)) return 100;
                // the words of the line (a word can run over several pieces) as Word draws them, and its spaces
                var words = new List<double> { 0 };
                var blanks = new List<double>();
                double natural = 0;
                foreach (var r in l.Runs)
                {
                    double whole = WordPt(r, bodyFont, l.Rtl), parts = 0;
                    natural += whole;
                    if (string.IsNullOrEmpty(r.Text)) continue;
                    double blank = r.Text.IndexOf(' ') < 0 ? 0 : WordPt(Piece(r, "\u0640 \u0640"), bodyFont, l.Rtl) - WordPt(Piece(r, "\u0640\u0640"), bodyFont, l.Rtl);
                    var ms = SpaceOrWord.Matches(r.Text).Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value).ToList();
                    var ws = ms.Select(m => m == " " ? blank : WordPt(Piece(r, m), bodyFont, l.Rtl)).ToList();
                    parts = ws.Sum();
                    for (int i = 0; i < ms.Count; i++)
                    {
                        double w = parts > 0 ? ws[i] * whole / parts : 0;
                        if (ms[i] == " ") { blanks.Add(w); words.Add(0); }
                        else words[words.Count - 1] += w;
                    }
                }
                if (natural < 3) return 100;
                bool known = l.Widths != null && l.Widths.Count == words.Count + blanks.Count;
                double letters = words.Sum(), room = blanks.Sum();
                double k = known ? l.Widths.Where((w, i) => i % 2 == 0).Sum() / Math.Max(0.1, letters) : target / natural;
                if (k < 0.7 || k > 1.7) return 100;
                int scale = 100;
                if (Math.Abs(k - 1) * letters > room * 0.2)
                    for (int w = 70; w <= 185; w++) if (Math.Abs(ScaleEffect(w) - k) < Math.Abs(ScaleEffect(scale) - k) - 1e-6) scale = w;
                if (blanks.Count == 0) return scale;
                double eff = ScaleEffect(scale), late = 0, even = (target - natural * ScaleEffect(scale)) / blanks.Count;
                spacing = new int[blanks.Count];
                for (int i = 0; i < blanks.Count; i++)
                {
                    double want = known ? l.Widths[2 * i] - words[i] * eff + l.Widths[2 * i + 1] - blanks[i] * eff : even;
                    want += late;
                    double give = Math.Max(-blanks[i] * eff * 0.6, known ? want : Math.Min(want, blanks[i]));
                    spacing[i] = (int)Math.Round(give * 20);
                    late = known ? want - spacing[i] / 20.0 : 0;
                }
                if (spacing.All(x => x == 0)) spacing = null;
                return scale;
            }
            catch { spacing = null; return 100; }
        }

        /// How much wider (or narrower) Word really draws text with a character scale of w percent (measured in Word at
        /// 11 and 14 pt, from 70 to 180%: half a percent less than asked).
        static double ScaleEffect(int w) { return w == 100 ? 1 : (w - 0.5) / 100; }

        /// Width of a run as Word lays it out, in points: from the font's own proportions, measured at 20 times the size
        /// (checked against Word in five fonts from 8 to 20 pt: within 1%, where the size on screen is off by up to 20%).
        internal static double WordPt(PdfText.Run r, string bodyFont, bool rtl)
        {
            // (measured right to left, digits come out as Arabic-Indic ones, which are wider)
            return MeasurePt(r, bodyFont, rtl && r.Dir != 2, 20);
        }

        /// The same as the screen shows it, in whole pixels at 96 DPI (the PowerPoint writer is tuned to this one).
        internal static double MeasurePt(PdfText.Run r, string bodyFont, bool rtl, int zoom = 1)
        {
            if (r.Image != null || string.IsNullOrEmpty(r.Text)) return 0;
            if (measureG == null)
            {
                measureBmp = new System.Drawing.Bitmap(1, 1);
                measureBmp.SetResolution(96, 96);
                measureG = System.Drawing.Graphics.FromImage(measureBmp);
            }
            string family = string.IsNullOrEmpty(r.Font) ? bodyFont : r.Font;
            var style = (r.Bold ? System.Drawing.FontStyle.Bold : 0) | (r.Italic ? System.Drawing.FontStyle.Italic : 0);
            var f = MeasureFont(family ?? "Segoe UI", (float)Math.Max(1, r.Size) * zoom, style);
            {
                var flags = System.Windows.Forms.TextFormatFlags.NoPadding | System.Windows.Forms.TextFormatFlags.SingleLine |
                            System.Windows.Forms.TextFormatFlags.NoPrefix | (rtl ? System.Windows.Forms.TextFormatFlags.RightToLeft : 0);
                var size = System.Windows.Forms.TextRenderer.MeasureText(measureG, r.Text.Replace("\n", " "), f, new System.Drawing.Size(int.MaxValue, int.MaxValue), flags);
                return size.Width * 72.0 / 96 / zoom;
            }
        }

        /// Where Word puts the baseline inside an exact-height line. Measured in Word: it shares the line between the
        /// font's ascent and descent in their own proportion (Arial: 81% above the baseline), whatever the font size,
        /// so the baseline sits lineH × AscentShare below the line's top.
        static readonly Dictionary<string, double> ascentShares = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        static double AscentShare(string font)
        {
            font = string.IsNullOrEmpty(font) ? "Arial" : font;
            lock (ascentShares)
            {
                double v;
                if (ascentShares.TryGetValue(font, out v)) return v;
                v = 0.81;
                try
                {
                    using (var ff = new System.Drawing.FontFamily(font))
                    {
                        var st = ff.IsStyleAvailable(System.Drawing.FontStyle.Regular) ? System.Drawing.FontStyle.Regular : System.Drawing.FontStyle.Bold;
                        double a = ff.GetCellAscent(st), d = ff.GetCellDescent(st);
                        if (a > 0 && d >= 0) v = Math.Max(0.6, Math.Min(0.95, a / (a + d)));
                    }
                }
                catch { }   // a font that isn't installed: Word falls back to something Arial-like
                ascentShares[font] = v;
                return v;
            }
        }

        /// Paragraphs, pictures, tables and side-by-side columns of one page (or of one column inside a page).
        static string RenderBlocks(List<PdfText.Block> blocks, double contentWidth, double boxL, double boxR, bool docRtl, string bodyFont, double bodySize,
                                   ref bool breakBefore, ref string anchor)
        {
            var body = new StringBuilder();
            for (int i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                if (b.Kind == PdfText.Kind.Row || b.Kind == PdfText.Kind.Columns)
                {
                    // a table can't carry a page break or an anchored background: put them in a paragraph first
                    if (breakBefore || anchor != null)
                    {
                        body.Append(Paragraph(Ppr(null, breakBefore, b.Rtl, null, -1, 0, false), anchor != null ? "<w:r>" + anchor + "</w:r>" : ""));
                        breakBefore = false; anchor = null;
                    }
                    if (b.Kind == PdfText.Kind.Columns)
                    {
                        body.Append(ColumnsXml(b, contentWidth, boxL, boxR, docRtl, bodyFont, bodySize));
                        continue;
                    }
                    int end = i;
                    while (end + 1 < blocks.Count && blocks[end + 1].Kind == PdfText.Kind.Row) end++;
                    body.Append(Table(blocks.GetRange(i, end - i + 1), contentWidth, bodyFont, bodySize));
                    i = end;
                    continue;
                }
                var runs = new StringBuilder();
                if (anchor != null) { runs.Append("<w:r>").Append(anchor).Append("</w:r>"); anchor = null; }
                if (b.Kind == PdfText.Kind.Image)
                {
                    if (b.Image == null || !File.Exists(b.Image)) continue;
                    var m = AddMedia(curMedia, b.Image);
                    double w = b.ImageW, h = b.ImageH;
                    if (w > contentWidth && w > 0) { h = h * contentWidth / w; w = contentWidth; }
                    runs.Append("<w:r>").Append(InlineXml(m, ++curDocPr, Emu(w), Emu(h))).Append("</w:r>");
                    body.Append(Paragraph(Ppr(null, breakBefore, docRtl, ImageAlign(b.ImageRect, boxL, boxR), -1, b.SpaceAfter, false), runs.ToString()));
                    breakBefore = false;
                    continue;
                }
                foreach (var r in b.Runs) runs.Append(RunXml(r, bodyFont, bodySize));
                string style = b.Kind == PdfText.Kind.Heading1 ? "Heading1" : b.Kind == PdfText.Kind.Heading2 ? "Heading2" : b.Kind == PdfText.Kind.Heading3 ? "Heading3" : null;
                body.Append(Paragraph(Ppr(style, breakBefore, b.Rtl, b.Align, b.Shade, b.SpaceAfter, b.Kind == PdfText.Kind.Bullet), runs.ToString()));
                breakBefore = false;
            }
            return body.ToString();
        }

        /// Side-by-side columns as a borderless table: one cell per column, each laid out like a small page.
        static string ColumnsXml(PdfText.Block b, double contentWidth, double boxL, double boxR, bool docRtl, string bodyFont, double bodySize)
        {
            int n = b.Columns.Count;
            int cellW = (int)Math.Round(contentWidth * 20 / n);
            double gutter = b.ImageW > boxL && b.ImageW < boxR ? b.ImageW : (boxL + boxR) / 2;
            var sb = new StringBuilder("<w:tbl><w:tblPr>");
            if (b.Rtl) sb.Append("<w:bidiVisual/>");
            sb.Append("<w:tblW w:w=\"" + cellW * n + "\" w:type=\"dxa\"/><w:tblLayout w:type=\"fixed\"/><w:tblBorders>");
            foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" }) sb.Append("<w:" + side + " w:val=\"nil\"/>");
            sb.Append("</w:tblBorders><w:tblCellMar><w:left w:w=\"80\" w:type=\"dxa\"/><w:right w:w=\"80\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
            for (int c = 0; c < n; c++) sb.Append("<w:gridCol w:w=\"" + cellW + "\"/>");
            sb.Append("</w:tblGrid><w:tr>");
            for (int c = 0; c < n; c++)
            {
                // the horizontal range of this column on the page, for aligning its pictures
                bool rightSide = b.Rtl ? c == 0 : c == n - 1;
                double l = n == 2 ? (rightSide ? gutter : boxL) : boxL, r = n == 2 ? (rightSide ? boxR : gutter) : boxR;
                bool noBreak = false; string noAnchor = null;
                string inner = RenderBlocks(b.Columns[c], contentWidth / n - 8, l, r, docRtl, bodyFont, bodySize, ref noBreak, ref noAnchor);
                if (inner.Length == 0 || inner.EndsWith("</w:tbl>", StringComparison.Ordinal)) inner += "<w:p/>";
                sb.Append("<w:tc><w:tcPr><w:tcW w:w=\"" + cellW + "\" w:type=\"dxa\"/></w:tcPr>").Append(inner).Append("</w:tc>");
            }
            sb.Append("</w:tr></w:tbl>");
            return sb.ToString();
        }

        // ---------- pieces ----------

        static string Paragraph(string ppr, string runs) { return "<w:p>" + ppr + runs + "</w:p>"; }

        static string Ppr(string style, bool pageBreak, bool rtl, string align, int shade, double spaceAfter, bool bullet)
        {
            var sb = new StringBuilder("<w:pPr>");
            if (style != null) sb.Append("<w:pStyle w:val=\"" + style + "\"/>");
            if (pageBreak) sb.Append("<w:pageBreakBefore/>");
            if (bullet) sb.Append("<w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"1\"/></w:numPr>");
            if (shade >= 0) sb.Append("<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"" + Hex(shade) + "\"/>");
            if (rtl) sb.Append("<w:bidi/>");
            sb.Append("<w:spacing w:before=\"0\" w:after=\"" + Math.Max(0, (int)Math.Round(spaceAfter * 20 * 0.8)) + "\"/>");
            string jc = Jc(align, rtl);
            if (jc != null) sb.Append("<w:jc w:val=\"" + jc + "\"/>");
            sb.Append("</w:pPr>");
            return sb.ToString();
        }

        /// In a right-to-left paragraph Word reads "left"/"right" from the reading side, so the natural side needs no value.
        static string Jc(string align, bool rtl)
        {
            switch (align)
            {
                case "center": return "center";
                case "both": return "both";
                case "right": return rtl ? null : "right";
                case "left": return rtl ? "right" : null;
                default: return null;
            }
        }

        static string RunXml(PdfText.Run r, string bodyFont, double bodySize, int scale = 100, int spacing = 0)
        {
            if (r.Image != null)
            {
                if (!File.Exists(r.Image) || curMedia == null) return "";
                var m = AddMedia(curMedia, r.Image);
                return "<w:r>" + InlineXml(m, ++curDocPr, Emu(r.ImageW), Emu(r.ImageH)) + "</w:r>";
            }
            if (string.IsNullOrEmpty(r.Text)) return "";
            var sb = new StringBuilder("<w:r><w:rPr>");
            string font = string.IsNullOrEmpty(r.Font) ? bodyFont : r.Font;
            if (font != bodyFont) sb.Append("<w:rFonts w:ascii=\"" + X(font) + "\" w:hAnsi=\"" + X(font) + "\" w:cs=\"" + X(font) + "\" w:eastAsia=\"" + X(font) + "\"/>");
            if (r.Bold) sb.Append("<w:b/><w:bCs/>");
            if (r.Italic) sb.Append("<w:i/><w:iCs/>");
            if (!IsBlack(r.Color)) sb.Append("<w:color w:val=\"" + Hex(r.Color) + "\"/>");
            if (spacing != 0) sb.Append("<w:spacing w:val=\"" + spacing + "\"/>");
            if (scale != 100) sb.Append("<w:w w:val=\"" + scale + "\"/>");
            if (Math.Abs(r.Rise) >= 0.5) sb.Append("<w:position w:val=\"" + (int)Math.Round(r.Rise * 2) + "\"/>");
            if (r.Size > 0 && Math.Abs(r.Size - bodySize) > 0.25) { int hp = (int)Math.Round(r.Size * 2); sb.Append("<w:sz w:val=\"" + hp + "\"/><w:szCs w:val=\"" + hp + "\"/>"); }
            // Word turns a date, a link or a formula around inside a run marked right-to-left ("2026/12/3" shows as
            // "3/12/2026"), so the left-to-right pieces of an Arabic line go without the mark
            if (r.Dir == 1 || (r.Dir == 0 && r.Text.Any(IsRtlChar))) sb.Append("<w:rtl/>");
            // a line break inside a cell ("\n") becomes a Word line break
            string body = string.Join("</w:t><w:br/><w:t xml:space=\"preserve\">", r.Text.Split('\n').Select(X));
            sb.Append("</w:rPr><w:t xml:space=\"preserve\">").Append(body).Append("</w:t></w:r>");
            return sb.ToString();
        }

        /// Where a picture sat across the text column: centred, against one side, or nearer one side.
        static string ImageAlign(System.Drawing.RectangleF rc, double boxL, double boxR)
        {
            double width = boxR - boxL, centre = (rc.X + rc.Right) / 2;
            if (Math.Abs(centre - (boxL + boxR) / 2) < width * 0.06) return "center";
            if (rc.Right >= boxR - 15 && rc.X > boxL + 15) return "right";
            if (rc.X <= boxL + 15 && rc.Right < boxR - 15) return "left";
            return centre > (boxL + boxR) / 2 ? "right" : "left";
        }

        static string Table(List<PdfText.Block> rows, double contentWidth, string bodyFont, double bodySize)
        {
            int cols = rows.Max(r => r.CellRuns.Count);
            bool rtl = rows.Any(r => r.Rtl);
            // column widths from how wide each column's text is in the PDF, plus cell padding
            var widths = new double[cols];
            foreach (var r in rows)
                for (int c = 0; c < cols && r.CellLeft != null && c < r.CellLeft.Count; c++)
                    widths[c] = Math.Max(widths[c], r.CellRight[c] - r.CellLeft[c]);
            for (int c = 0; c < cols; c++) widths[c] = Math.Max(36, widths[c] + 18);
            double sum = widths.Sum();
            if (sum > contentWidth) for (int c = 0; c < cols; c++) widths[c] *= contentWidth / sum;
            var colW = widths.Select(w => (int)Math.Round(w * 20)).ToArray();
            var sb = new StringBuilder("<w:tbl><w:tblPr>");
            if (rtl) sb.Append("<w:bidiVisual/>");
            sb.Append("<w:tblW w:w=\"" + colW.Sum() + "\" w:type=\"dxa\"/><w:tblLayout w:type=\"fixed\"/><w:tblBorders>");
            foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
                sb.Append("<w:" + side + " w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"A6A6A6\"/>");
            sb.Append("</w:tblBorders><w:tblCellMar><w:left w:w=\"100\" w:type=\"dxa\"/><w:right w:w=\"100\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr><w:tblGrid>");
            for (int c = 0; c < cols; c++) sb.Append("<w:gridCol w:w=\"" + colW[c] + "\"/>");
            sb.Append("</w:tblGrid>");
            foreach (var row in rows)
            {
                sb.Append("<w:tr>");
                for (int c = 0; c < cols; c++)
                {
                    sb.Append("<w:tc><w:tcPr><w:tcW w:w=\"" + colW[c] + "\" w:type=\"dxa\"/>");
                    int shade = row.CellShade != null && c < row.CellShade.Count ? row.CellShade[c] : -1;
                    if (shade >= 0) sb.Append("<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"" + Hex(shade) + "\"/>");
                    sb.Append("</w:tcPr><w:p><w:pPr>" + (row.Rtl ? "<w:bidi/>" : "") + "<w:spacing w:before=\"40\" w:after=\"40\"/></w:pPr>");
                    if (c < row.CellRuns.Count)
                        foreach (var r in row.CellRuns[c])
                        {
                            double room = colW[c] / 20.0 - 10;
                            if (r.Image != null && r.ImageW > room && room > 10) { r.ImageH = r.ImageH * room / r.ImageW; r.ImageW = room; }
                            sb.Append(RunXml(r, bodyFont, bodySize));
                        }
                    sb.Append("</w:p></w:tc>");
                }
                sb.Append("</w:tr>");
            }
            sb.Append("</w:tbl>");
            return sb.ToString();
        }

        static Media AddMedia(List<Media> media, string file)
        {
            var existing = media.FirstOrDefault(m => string.Equals(m.Source, file, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            var m2 = new Media { Id = "rIdImg" + (media.Count + 1), Name = "image" + (media.Count + 1) + Path.GetExtension(file).ToLowerInvariant(), Source = file };
            media.Add(m2);
            return m2;
        }

        static string Graphic(Media m, int id, long cx, long cy)
        {
            return "<a:graphic><a:graphicData uri=\"http://schemas.openxmlformats.org/drawingml/2006/picture\"><pic:pic>" +
                   "<pic:nvPicPr><pic:cNvPr id=\"" + id + "\" name=\"" + m.Name + "\"/><pic:cNvPicPr/></pic:nvPicPr>" +
                   "<pic:blipFill><a:blip r:embed=\"" + m.Id + "\"/><a:stretch><a:fillRect/></a:stretch></pic:blipFill>" +
                   "<pic:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"" + cx + "\" cy=\"" + cy + "\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></pic:spPr>" +
                   "</pic:pic></a:graphicData></a:graphic>";
        }

        static string InlineXml(Media m, int id, long cx, long cy)
        {
            return "<w:drawing><wp:inline distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\"><wp:extent cx=\"" + cx + "\" cy=\"" + cy + "\"/>" +
                   "<wp:docPr id=\"" + id + "\" name=\"Picture " + id + "\"/><wp:cNvGraphicFramePr><a:graphicFrameLocks noChangeAspect=\"1\"/></wp:cNvGraphicFramePr>" +
                   Graphic(m, id, cx, cy) + "</wp:inline></w:drawing>";
        }

        /// A picture pinned to the page behind the text (full-page backgrounds).
        static string AnchorXml(Media m, int id, long x, long y, long cx, long cy, string vFrom = "page")
        {
            return "<w:drawing><wp:anchor distT=\"0\" distB=\"0\" distL=\"0\" distR=\"0\" simplePos=\"0\" relativeHeight=\"0\" behindDoc=\"1\" locked=\"1\" layoutInCell=\"1\" allowOverlap=\"1\">" +
                   "<wp:simplePos x=\"0\" y=\"0\"/><wp:positionH relativeFrom=\"page\"><wp:posOffset>" + x + "</wp:posOffset></wp:positionH>" +
                   "<wp:positionV relativeFrom=\"" + vFrom + "\"><wp:posOffset>" + y + "</wp:posOffset></wp:positionV>" +
                   "<wp:extent cx=\"" + cx + "\" cy=\"" + cy + "\"/><wp:effectExtent l=\"0\" t=\"0\" r=\"0\" b=\"0\"/><wp:wrapNone/>" +
                   "<wp:docPr id=\"" + id + "\" name=\"Background " + id + "\"/><wp:cNvGraphicFramePr/>" + Graphic(m, id, cx, cy) + "</wp:anchor></w:drawing>";
        }

        static string Styles(string font, double size, bool rtl)
        {
            int hp = (int)Math.Round(size * 2);
            string f = X(font);
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:styles xmlns:w=\"" + W + "\">");
            sb.Append("<w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii=\"" + f + "\" w:hAnsi=\"" + f + "\" w:cs=\"" + f + "\" w:eastAsia=\"" + f + "\"/>" +
                      "<w:sz w:val=\"" + hp + "\"/><w:szCs w:val=\"" + hp + "\"/><w:lang w:val=\"en-US\" w:bidi=\"ar-SA\"/></w:rPr></w:rPrDefault>" +
                      "<w:pPrDefault><w:pPr><w:spacing w:after=\"0\" w:line=\"259\" w:lineRule=\"auto\"/></w:pPr></w:pPrDefault></w:docDefaults>");
            sb.Append("<w:style w:type=\"paragraph\" w:default=\"1\" w:styleId=\"Normal\"><w:name w:val=\"Normal\"/><w:qFormat/></w:style>");
            for (int i = 1; i <= 3; i++)
                sb.Append("<w:style w:type=\"paragraph\" w:styleId=\"Heading" + i + "\"><w:name w:val=\"heading " + i + "\"/><w:basedOn w:val=\"Normal\"/><w:next w:val=\"Normal\"/><w:qFormat/>" +
                          "<w:pPr><w:keepNext/><w:outlineLvl w:val=\"" + (i - 1) + "\"/></w:pPr></w:style>");
            sb.Append("<w:style w:type=\"paragraph\" w:styleId=\"ListParagraph\"><w:name w:val=\"List Paragraph\"/><w:basedOn w:val=\"Normal\"/></w:style>");
            sb.Append("<w:style w:type=\"table\" w:default=\"1\" w:styleId=\"TableNormal\"><w:name w:val=\"Normal Table\"/><w:tblPr><w:tblCellMar><w:left w:w=\"108\" w:type=\"dxa\"/><w:right w:w=\"108\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr></w:style>");
            sb.Append("</w:styles>");
            return sb.ToString();
        }

        static string Numbering(bool rtl)
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:numbering xmlns:w=\"" + W + "\">" +
                   "<w:abstractNum w:abstractNumId=\"0\"><w:multiLevelType w:val=\"singleLevel\"/><w:lvl w:ilvl=\"0\"><w:start w:val=\"1\"/><w:numFmt w:val=\"bullet\"/>" +
                   "<w:lvlText w:val=\"•\"/><w:lvlJc w:val=\"left\"/><w:pPr><w:ind w:left=\"720\" w:hanging=\"360\"/></w:pPr><w:rPr><w:rFonts w:ascii=\"Arial\" w:hAnsi=\"Arial\" w:cs=\"Arial\"/></w:rPr></w:lvl></w:abstractNum>" +
                   "<w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num></w:numbering>";
        }

        static void Entry(ZipArchive zip, string name, string content)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using (var s = e.Open())
            {
                var bytes = new UTF8Encoding(false).GetBytes(content);
                s.Write(bytes, 0, bytes.Length);
            }
        }

        // ---------- small helpers ----------

        static bool IsRtlChar(char c) { return (c >= 0x0590 && c <= 0x08FF) || (c >= 0xFB1D && c <= 0xFDFF) || (c >= 0xFE70 && c <= 0xFEFF); }
        static bool IsBlack(int c) { return ((c >> 16) & 255) < 40 && ((c >> 8) & 255) < 40 && (c & 255) < 40; }
        static string Hex(int c) { return (c & 0xFFFFFF).ToString("X6"); }
        static long Emu(double pt) { return (long)Math.Round(Math.Max(1, pt) * 12700); }
        static int Tw(double pt) { return (int)Math.Round(pt * 20); }

        /// XML text: escaped, without characters XML does not allow.
        static string X(string s)
        {
            if (s == null) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c < 0x20 && c != '\t') continue;
                if (c == 0xFFFE || c == 0xFFFF) continue;
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
