using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace EFISupportApp
{
    public class ReadPayBillNPS14PerScheduledPDFv3
    {
        // ------------------------------------------------------------------
        // All distances below are the values that work for the LANDSCAPE
        // layout (District Supply Officer / Thane bill, body font 6.68pt).
        // Some bills (e.g. Addl.Supt of Police ACB Nagpur) are rendered on a
        // portrait page with the whole table scaled down (body font 5.09pt,
        // i.e. scale ~0.76). Every distance is therefore multiplied by a
        // per-page "scale" (detected from the data row's font size) so one
        // set of constants serves both layouts. For the landscape bill
        // scale == 1.0, so its behaviour is unchanged.
        // ------------------------------------------------------------------
        private const double ReferenceFontSize = 6.68;

        private const double ColumnTolerance = 2.0;
        private const double RowGroupTolerance = 2.0;
        private const double PageEdgeBuffer = 20.0;
        private const double NameWordGap = 1.8;

        // Distance PRAN column starts to the left of the Basic column; used
        // only if PRAN start cannot be detected from the data itself.
        private const double PranOffsetFromBasic = 42.0;

        // Footer = "2 of 3 Employee Projected Report <date>" line sitting
        // 9.8pt above the "*Generated From New SEVAARTH System GOM" line.
        // Page footer is NOT scaled with the table. On a full page the last
        // record overlaps it, so those letters must be ignored.
        private const double FooterLineSpacing = 9.8;
        private const double FooterBaselineTolerance = 1.0;

        // FALLBACK ONLY (landscape bill). Used if no data row can be calibrated.
        private static readonly Dictionary<string, double> NumericColumnRightEdge = new()
        {
            { "basic", 205.2 },   // LEFT edge (Basic Pay is left-aligned)
            { "da", 283.7 },
            { "totalbasicda", 321.9 },
            { "npsregular", 403.2 },
            { "emp10", 706.4 },
            { "emp14", 744.9 },
            { "total24", 783.4 },
        };

        private static readonly string[] CalibrationColumnOrder =
        {
            "basic", "da", "totalbasicda", "npsregular",
            "delay0", "daarr0", "payarr0", "payarrdiff0",
            "emp10", "emp14", "total24"
        };

        private static readonly string[] KeptAnchorKeys =
        {
            "basic", "da", "totalbasicda", "npsregular", "emp10", "emp14", "total24"
        };

        private static readonly Regex PlainNumber = new Regex(@"^[\d,]+$", RegexOptions.Compiled);
        // On tightly scaled pages a number can be glued to the following "-" ("5,648-")
        private static readonly Regex NumberGluedToDash = new Regex(@"^([\d,]+)-+$", RegexOptions.Compiled);
        private static readonly Regex CodeInParens = new Regex(@"\(([A-Za-z0-9]+)\)", RegexOptions.Compiled);

        private static readonly HashSet<string> LeftAlignedKeys = new() { "basic" };

        // A plain-number token with its geometry (built from PdfPig words).
        private sealed class NumTok
        {
            public string Text = "";
            public double Left, Right, Y, Size;
        }

        private static double EdgeFor(string key, NumTok t) =>
            LeftAlignedKeys.Contains(key) ? t.Left : t.Right;

        public static DataSet ExtractFromPdf(string pdfPath)
        {
            var ds = new DataSet("NpsContributionReport");

            var masterTable = new DataTable("Master");
            masterTable.Columns.Add("Field");
            masterTable.Columns.Add("Value");
            ds.Tables.Add(masterTable);

            var dataTable = BuildEmptyDataTable();
            ds.Tables.Add(dataTable);

            var debugTable = new DataTable("Debug");
            debugTable.Columns.Add("Step");
            debugTable.Columns.Add("Detail");
            ds.Tables.Add(debugTable);

            using var document = PdfDocument.Open(pdfPath);

            int srNo = 0;
            bool masterCaptured = false;
            int pageNum = 0;

            Dictionary<string, double>? cachedAnchors = null;
            double cachedScale = 1.0;

            foreach (var page in document.GetPages())
            {
                pageNum++;
                var words = page.GetWords().ToList();
                var letters = page.Letters;

                if (!masterCaptured)
                {
                    CaptureMasterInfo(words, masterTable);
                    masterCaptured = true;
                }

                var toks = BuildNumberTokens(words);

                // ---- 0. Self-calibrate this page's numeric column anchors + scale ----
                var detectedAnchors = DetectNumericColumnAnchors(toks, out double detectedScale);
                Dictionary<string, double> columnAnchors;
                double scale;
                if (detectedAnchors != null)
                {
                    columnAnchors = detectedAnchors;
                    scale = detectedScale;
                    cachedAnchors = detectedAnchors;
                    cachedScale = detectedScale;
                    debugTable.Rows.Add($"Page {pageNum}", $"Self-calibrated column anchors from this page's data row. scale={scale:0.###}");
                }
                else if (cachedAnchors != null)
                {
                    columnAnchors = cachedAnchors;
                    scale = cachedScale;
                    debugTable.Rows.Add($"Page {pageNum}", "No data row to self-calibrate from -- reusing previous page's anchors.");
                }
                else
                {
                    columnAnchors = NumericColumnRightEdge;
                    scale = 1.0;
                    debugTable.Rows.Add($"Page {pageNum}", "No data row to self-calibrate from -- falling back to hardcoded anchors (may be wrong for this bill).");
                }

                double colTol = ColumnTolerance * scale;
                double rowTol = RowGroupTolerance * scale;
                double edgeBuffer = PageEdgeBuffer * scale;

                // ---- 1. Numeric columns ----
                var numericBuckets = columnAnchors.Keys.ToDictionary(k => k, k => new List<(double Y, string Text)>());

                foreach (var t in toks)
                {
                    foreach (var kv in columnAnchors)
                    {
                        if (Math.Abs(EdgeFor(kv.Key, t) - kv.Value) <= colTol)
                        {
                            numericBuckets[kv.Key].Add((t.Y, t.Text));
                            break;
                        }
                    }
                }

                foreach (var key in numericBuckets.Keys.ToList())
                    numericBuckets[key] = numericBuckets[key].OrderByDescending(t => t.Y).ToList(); // top -> bottom

                int n = numericBuckets["basic"].Count;
                debugTable.Rows.Add($"Page {pageNum}: employee rows detected (Basic column count)", n.ToString());

                if (n == 0)
                {
                    debugTable.Rows.Add($"Page {pageNum}", "No numeric data rows found -- skipping (likely a non-data page).");
                    continue;
                }

                var mainY = numericBuckets["basic"].Select(t => t.Y).ToList();

                // ---- Letters of the data area only (drop footer, drop header/master text) ----
                var isFooter = BuildFooterPredicate(words);
                double topY = mainY[0] + edgeBuffer;
                double botY = mainY[n - 1] - edgeBuffer;
                var dataLetters = letters
                    .Where(l => !isFooter(l)
                             && l.GlyphRectangle.Centroid.Y <= topY
                             && l.GlyphRectangle.Centroid.Y > botY)
                    .ToList();

                // ---- Column boundaries for Name | PRAN, derived from this page ----
                double basicLeft = columnAnchors["basic"];
                double pranMaxX = basicLeft - 1.5 * scale;
                double pranLeft = DetectPranLeft(dataLetters, pranMaxX, scale, rowTol)
                                  ?? (basicLeft - PranOffsetFromBasic * scale);
                double nameMaxX = pranLeft - 1.0 * scale;
                double pranMinX = nameMaxX;

                debugTable.Rows.Add($"Page {pageNum} layout",
                    $"basicLeft={basicLeft:0.0} pranLeft={pranLeft:0.0} nameMaxX={nameMaxX:0.0} pranMaxX={pranMaxX:0.0}");

                // ---- 2. PRAN ----
                var pranLetters = dataLetters
                    .Where(l => l.GlyphRectangle.Left >= pranMinX && l.GlyphRectangle.Left < pranMaxX
                            && l.Value.Length > 0 && char.IsDigit(l.Value[0]))
                    .OrderByDescending(l => l.GlyphRectangle.Centroid.Y)
                    .ThenBy(l => l.GlyphRectangle.Left)
                    .ToList();

                var pranRows = GroupLettersIntoRows(pranLetters, rowTol);
                var pranTokens = pranRows
                    .Select(r => (Y: r[0].GlyphRectangle.Centroid.Y,
                                   Text: string.Concat(r.OrderBy(c => c.GlyphRectangle.Left).Select(c => c.Value))))
                    .OrderByDescending(t => t.Y)
                    .ToList();
                var pran1 = pranTokens.Where(t => t.Text.Length >= 8).ToList();
                var pran2 = pranTokens.Where(t => t.Text.Length < 8).ToList();

                // ---- 3. Name + Code ----
                var nameCodeLetters = dataLetters.Where(l => l.GlyphRectangle.Left < nameMaxX).ToList();

                var bands = new List<(double Upper, double Lower)>();
                for (int i = 0; i < n; i++)
                {
                    double upper = (i == 0) ? mainY[i] + edgeBuffer : (mainY[i - 1] + mainY[i]) / 2.0;
                    double lower = (i == n - 1) ? mainY[i] - edgeBuffer : (mainY[i] + mainY[i + 1]) / 2.0;
                    bands.Add((upper, lower));
                }

                int matchFailCount = 0;

                for (int i = 0; i < n; i++)
                {
                    var (upper, lower) = bands[i];
                    var bandLetters = nameCodeLetters
                        .Where(l => l.GlyphRectangle.Centroid.Y <= upper && l.GlyphRectangle.Centroid.Y > lower)
                        .OrderByDescending(l => l.GlyphRectangle.Centroid.Y)
                        .ThenBy(l => l.GlyphRectangle.Left)
                        .ToList();

                    var rowGroups = GroupLettersIntoRows(bandLetters, rowTol);

                    var nameParts = new List<string>();
                    string? codeVal = null;

                    foreach (var row in rowGroups)
                    {
                        var ordered = row.OrderBy(c => c.GlyphRectangle.Left).ToList();

                        StringBuilder sb = new StringBuilder();

                        for (int j = 0; j < ordered.Count; j++)
                        {
                            if (j > 0)
                            {
                                double gap = ordered[j].GlyphRectangle.Left - ordered[j - 1].GlyphRectangle.Right;
                                if (gap > NameWordGap * scale)
                                    sb.Append(' ');
                            }
                            sb.Append(ordered[j].Value);
                        }

                        string txt = sb.ToString();

                        if (txt.Contains('('))
                        {
                            var m = CodeInParens.Match(txt);
                            if (m.Success) codeVal = m.Groups[1].Value;
                        }
                        else
                        {
                            string stripped = Regex.Replace(txt, @"\d+", " ");
                            stripped = Regex.Replace(stripped, @"(?<=[a-z])(?=[A-Z])", " "); // employee space issue
                            stripped = Regex.Replace(stripped, @"\s+", " ").Trim();
                            if (stripped.Length > 0) nameParts.Add(stripped);
                        }
                    }

                    string basic = numericBuckets["basic"][i].Text;
                    string? da = numericBuckets["da"].Count > i ? numericBuckets["da"][i].Text : null;
                    string? totalBasicDa = numericBuckets["totalbasicda"].Count > i ? numericBuckets["totalbasicda"][i].Text : null;
                    string? npsRegular = numericBuckets["npsregular"].Count > i ? numericBuckets["npsregular"][i].Text : null;
                    string? emp10 = numericBuckets["emp10"].Count > i ? numericBuckets["emp10"][i].Text : null;
                    string? emp14 = numericBuckets["emp14"].Count > i ? numericBuckets["emp14"][i].Text : null;
                    string? total24 = numericBuckets["total24"].Count > i ? numericBuckets["total24"][i].Text : null;
                    string pranFull = (pran1.Count > i ? pran1[i].Text : "") + (pran2.Count > i ? pran2[i].Text : "");

                    if (da == null || totalBasicDa == null || total24 == null)
                    {
                        matchFailCount++;
                        if (matchFailCount <= 10)
                            debugTable.Rows.Add($"Page {pageNum} record #{i + 1} incomplete",
                                $"basic={basic} da={da} totalBasicDa={totalBasicDa} total24={total24}");
                        continue;
                    }

                    srNo++;
                    var row2 = dataTable.NewRow();
                    row2["SrNo"] = srNo;
                    row2["EmployeeName"] = string.Join(" ", nameParts);
                    row2["EmployeeCode"] = codeVal ?? string.Empty;
                    row2["PranNo"] = pranFull;
                    row2["BasicPay"] = ParseAmount(basic);
                    row2["DaAmount"] = ParseAmount(da);
                    row2["TotalBasicPlusDa"] = ParseAmount(totalBasicDa);
                    row2["NpsRegularAmt"] = npsRegular != null ? ParseAmount(npsRegular) : 0m;
                    row2["Total10PercentEmployee"] = emp10 != null ? ParseAmount(emp10) : 0m;
                    row2["Total14PercentEmployer"] = emp14 != null ? ParseAmount(emp14) : 0m;
                    row2["Total24PercentContribution"] = ParseAmount(total24);
                    dataTable.Rows.Add(row2);
                }

                debugTable.Rows.Add($"Page {pageNum} records where a required field was missing", matchFailCount.ToString());
            }

            debugTable.Rows.Add("Rows successfully parsed", dataTable.Rows.Count.ToString());
            CaptureGrandTotal(dataTable, masterTable);

            return ds;
        }

        // ---------------------------------------------------------------
        // Plain-number tokens with geometry. A number glued to a trailing
        // "-" (seen on scaled pages, e.g. "5,648-") is split so the number
        // keeps its own right edge.
        // ---------------------------------------------------------------
        private static List<NumTok> BuildNumberTokens(List<Word> words)
        {
            var list = new List<NumTok>();
            foreach (var w in words)
            {
                string? text = null;
                double left = w.BoundingBox.Left, right = w.BoundingBox.Right;

                if (PlainNumber.IsMatch(w.Text))
                {
                    text = w.Text;
                }
                else
                {
                    var m = NumberGluedToDash.Match(w.Text);
                    if (!m.Success) continue;
                    var kept = w.Letters
                        .Where(l => l.Value.Length > 0 && (char.IsDigit(l.Value[0]) || l.Value[0] == ','))
                        .ToList();
                    if (kept.Count == 0) continue;
                    text = m.Groups[1].Value;
                    left = kept.Min(l => l.GlyphRectangle.Left);
                    right = kept.Max(l => l.GlyphRectangle.Right);
                }

                var sizes = w.Letters.Select(l => l.PointSize).Where(s => s > 0).OrderBy(s => s).ToList();
                list.Add(new NumTok
                {
                    Text = text,
                    Left = left,
                    Right = right,
                    Y = w.BoundingBox.Centroid.Y,
                    Size = sizes.Count > 0 ? sizes[sizes.Count / 2] : 0
                });
            }
            return list;
        }

        // ---------------------------------------------------------------
        // Derives this page's numeric-column anchors (and the page scale)
        // from the first row that has >= 11 plain numbers. The RIGHTMOST 11
        // numbers of that row are the Basic..Total24 cells (anything to the
        // left is Sr.No / PRAN digits). No absolute X cut-off is used, so it
        // works for any page size / scale.
        // ---------------------------------------------------------------
        private static Dictionary<string, double>? DetectNumericColumnAnchors(List<NumTok> toks, out double scale)
        {
            scale = 1.0;
            int need = CalibrationColumnOrder.Length;

            var rows = new List<List<NumTok>>();
            foreach (var t in toks.OrderByDescending(t => t.Y).ThenBy(t => t.Left))
            {
                var match = rows.FirstOrDefault(r => Math.Abs(r[0].Y - t.Y) <= RowGroupTolerance);
                if (match != null) match.Add(t);
                else rows.Add(new List<NumTok> { t });
            }

            var dataRow = rows.FirstOrDefault(r => r.Count >= need);
            if (dataRow == null) return null;

            var ordered = dataRow.OrderBy(t => t.Left).Skip(dataRow.Count - need).ToList();
            var full = new Dictionary<string, double>();
            for (int i = 0; i < need; i++)
                full[CalibrationColumnOrder[i]] = EdgeFor(CalibrationColumnOrder[i], ordered[i]);

            // page scale from font size of the calibration row
            var sizes = ordered.Select(t => t.Size).Where(s => s > 0).OrderBy(s => s).ToList();
            if (sizes.Count > 0)
            {
                double s = sizes[sizes.Count / 2] / ReferenceFontSize;
                if (Math.Abs(s - 1.0) < 0.03) s = 1.0;      // keep landscape bill exactly as before
                if (s >= 0.3 && s <= 3.0) scale = s;
            }

            return KeptAnchorKeys.ToDictionary(k => k, k => full[k]);
        }

        // PRAN = the only run of >= 10 consecutive digits left of the Basic
        // column. Its starting X (median over the page) is the Name|PRAN border.
        private static double? DetectPranLeft(List<Letter> dataLetters, double maxX, double scale, double rowTol)
        {
            var left = dataLetters
                .Where(l => l.GlyphRectangle.Left < maxX)
                .OrderByDescending(l => l.GlyphRectangle.Centroid.Y)
                .ThenBy(l => l.GlyphRectangle.Left)
                .ToList();

            var starts = new List<double>();
            foreach (var row in GroupLettersIntoRows(left, rowTol))
            {
                int run = 0;
                double runStart = 0;
                Letter? prev = null;
                foreach (var l in row.OrderBy(c => c.GlyphRectangle.Left))
                {
                    bool digit = l.Value.Length > 0 && char.IsDigit(l.Value[0]);
                    bool adjacent = prev != null && l.GlyphRectangle.Left - prev.GlyphRectangle.Right <= 2.0 * scale;
                    if (digit && run > 0 && adjacent) run++;
                    else if (digit) { run = 1; runStart = l.GlyphRectangle.Left; }
                    else run = 0;

                    if (run == 10) starts.Add(runStart);
                    prev = l;
                }
            }

            if (starts.Count == 0) return null;
            starts.Sort();
            return starts[starts.Count / 2];
        }

        // Letters of the page footer ("2 of 3 Employee Projected Report ..." and
        // "*Generated From New SEVAARTH System GOM"). On a full page the last
        // record overlaps them.
        private static Func<Letter, bool> BuildFooterPredicate(List<Word> words)
        {
            var gen = words.FirstOrDefault(w => w.Text.StartsWith("*Generated", StringComparison.OrdinalIgnoreCase));
            if (gen == null || gen.Letters.Count == 0) return _ => false;

            double baseB = gen.Letters[0].StartBaseLine.Y;
            double baseA = baseB + FooterLineSpacing;

            return l =>
            {
                double b = l.StartBaseLine.Y;
                return Math.Abs(b - baseB) <= FooterBaselineTolerance
                    || Math.Abs(b - baseA) <= FooterBaselineTolerance;
            };
        }

        private static List<List<Letter>> GroupLettersIntoRows(List<Letter> orderedLetters, double tolerance)
        {
            var rows = new List<List<Letter>>();
            foreach (var l in orderedLetters)
            {
                if (rows.Count > 0 &&
                    Math.Abs(rows[^1][0].GlyphRectangle.Centroid.Y - l.GlyphRectangle.Centroid.Y) <= tolerance)
                {
                    rows[^1].Add(l);
                }
                else
                {
                    rows.Add(new List<Letter> { l });
                }
            }
            return rows;
        }

        private static readonly (string Name, Type Type)[] DataColumns =
        {
            ("SrNo", typeof(int)),
            ("EmployeeName", typeof(string)),
            ("EmployeeCode", typeof(string)),
            ("PranNo", typeof(string)),
            ("BasicPay", typeof(decimal)),
            ("DaAmount", typeof(decimal)),
            ("TotalBasicPlusDa", typeof(decimal)),
            ("NpsRegularAmt", typeof(decimal)),
            ("Total10PercentEmployee", typeof(decimal)),
            ("Total14PercentEmployer", typeof(decimal)),
            ("Total24PercentContribution", typeof(decimal)),
        };

        private static DataTable BuildEmptyDataTable()
        {
            var table = new DataTable("NpsContribution");
            foreach (var (name, type) in DataColumns)
                table.Columns.Add(name, type);
            return table;
        }

        private static decimal ParseAmount(string value) =>
            decimal.Parse(value.Replace(",", ""), CultureInfo.InvariantCulture);

        private static void CaptureMasterInfo(List<Word> words, DataTable masterTable)
        {
            var rows = new List<(double Y, string Text)>();
            foreach (var w in words.OrderByDescending(w => w.BoundingBox.Centroid.Y).ThenBy(w => w.BoundingBox.Centroid.X))
            {
                double y = w.BoundingBox.Centroid.Y;
                int idx = rows.FindIndex(r => Math.Abs(r.Y - y) <= 3.0);
                if (idx == -1) rows.Add((y, w.Text));
                else rows[idx] = (rows[idx].Y, rows[idx].Text + " " + w.Text);
            }

            string fullText = string.Join("\n", rows.OrderByDescending(r => r.Y).Select(r => r.Text));

            AddIfMatch(masterTable, "Treasury", fullText, @"Treasury\s*:\s*(.+?)(?:\n|Name of the Office)");
            // Office name can wrap onto a 2nd line (e.g. "...Bureau\nNagpur (4601000413)"),
            // so read up to "Bill Group Name" and flatten the line break.
            AddIfMatch(masterTable, "Office Name", fullText, @"Name of the Office\s*:\s*(.+?)\s*Bill Group Name");
            AddIfMatch(masterTable, "Bill Group Name", fullText, @"Bill Group Name\s*:\s*(.+?)(?:\n|$)");
            AddIfMatch(masterTable, "Report Month", fullText, @"For the month of\s*(.+?)(?:\n|Treasury)");
            AddIfMatch(masterTable, "Report Generated On", fullText, @"Employee Projected Report\s*([\d\-: ]+)");
        }

        private static void CaptureGrandTotal(DataTable dataTable, DataTable masterTable)
        {
            if (dataTable.Rows.Count == 0) return;

            decimal totalBasic = dataTable.AsEnumerable().Sum(r => r.Field<decimal>("BasicPay"));
            decimal totalDa = dataTable.AsEnumerable().Sum(r => r.Field<decimal>("DaAmount"));
            decimal totalBasicDa = dataTable.AsEnumerable().Sum(r => r.Field<decimal>("TotalBasicPlusDa"));
            decimal total14 = dataTable.AsEnumerable().Sum(r => r.Field<decimal>("Total14PercentEmployer"));

            masterTable.Rows.Add("Grand Total Basic Pay", totalBasic.ToString("N0"));
            masterTable.Rows.Add("Grand Total DA", totalDa.ToString("N0"));
            masterTable.Rows.Add("Grand Total (Basic+DA)", totalBasicDa.ToString("N0"));
            masterTable.Rows.Add("Grand Total 14% Employer Contribution", total14.ToString("N0"));
            masterTable.Rows.Add("Employee Count", dataTable.Rows.Count.ToString());
        }

        private static void AddIfMatch(DataTable table, string field, string text, string pattern)
        {
            var m = Regex.Match(text, pattern, RegexOptions.Singleline);
            if (m.Success)
                table.Rows.Add(field, Regex.Replace(m.Groups[1].Value, @"\s*\n\s*", " ").Trim());
        }
    }
}
