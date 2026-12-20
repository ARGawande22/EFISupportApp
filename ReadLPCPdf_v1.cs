using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace EFISupportApp
{
    public class ReadLPCPdf_v1
    {
        static readonly string[] Months = { "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec", "Jan", "Feb" };

        static readonly Regex Pua = new(@"[\uE000-\uF8FF]", RegexOptions.Compiled);
        static readonly Regex Deva = new(@"[\u0900-\u097F]", RegexOptions.Compiled);
        static readonly Regex NumRx = new(@"^-?\d+(,\d{3})*(\.\d+)?$", RegexOptions.Compiled);
        static readonly Regex DateSlashRx = new(@"^\d{2}/\d{2}/\d{4}$", RegexOptions.Compiled);
        const string D = @"(\d{2}-\d{2}-\d{4})";
        // boundaries that ignore Marathi letters glued to digits (\b does not work there)
        const string NB = @"(?<![A-Za-z0-9])";
        const string NA = @"(?![A-Za-z0-9])";

        static readonly HashSet<string> Earnings = new(StringComparer.OrdinalIgnoreCase)
        { "Basic", "Dearness Allowance", "House Rent Allowance", "Transport Allowance", "CLA (5th Pay)" };
        static readonly HashSet<string> Summary = new(StringComparer.OrdinalIgnoreCase)
        { "Gross Salary", "Gross Total", "Total Deduction", "Net Pay" };
        static readonly HashSet<string> BillRows = new(StringComparer.OrdinalIgnoreCase)
        { "Voucher No", "Voucher Date", "Bill No", "Bill Date" };

        // ═════════════════ Public API : single file, many files, folder, stream ═════════════════

        /// <summary>One PDF, many PDFs, or folders (all *.pdf inside) – any mix.</summary>
        public static DataSet ParseToDataSet(params string[] pathsOrFolders) =>
            ParseToDataSet((IEnumerable<string>)pathsOrFolders);

        public static DataSet ParseToDataSet(IEnumerable<string> pathsOrFolders)
        {
            var files = new List<string>();
            foreach (var p in pathsOrFolders)
            {
                if (Directory.Exists(p))
                    files.AddRange(Directory.EnumerateFiles(p, "*.pdf", SearchOption.TopDirectoryOnly).OrderBy(x => x));
                else
                    files.Add(p);
            }

            var masters = new List<LpcMaster>();
            var bills = new List<LpcBill>();
            var details = new List<LpcDetail>();
            var errors = new List<LpcError>();

            foreach (var f in files)
            {
                try
                {
                    var (m, b, d) = Parse(f);
                    masters.Add(m); bills.AddRange(b); details.AddRange(d);
                }
                catch (Exception ex)   // one bad PDF must not stop the batch
                {
                    errors.Add(new LpcError(Path.GetFileName(f), ex.Message));
                }
            }
            return Build(masters, bills, details, errors);
        }

        /// <summary>Single PDF from a stream (e.g. file upload in ASP.NET).</summary>
        public static DataSet ParseToDataSet(Stream pdf, string fileName = "upload.pdf")
        {
            var (m, b, d) = Parse(pdf, fileName);
            return Build(new() { m }, b, d, new());
        }

        static DataSet Build(List<LpcMaster> m, List<LpcBill> b, List<LpcDetail> d, List<LpcError> e)
        {
            var ds = new DataSet("LPC");
            ds.Tables.Add(ToTable("Master", m));
            ds.Tables.Add(ToTable("Bills", b.Distinct().ToList()));      // table #2
            ds.Tables.Add(ToTable("Details", d.Distinct().ToList()));
            if (e.Count > 0) ds.Tables.Add(ToTable("Errors", e));
            return ds;
        }

        public static (LpcMaster master, List<LpcBill> bills, List<LpcDetail> details) Parse(string path)
        {
            using var fs = File.OpenRead(path);
            return Parse(fs, Path.GetFileName(path));
        }

        // ═════════════════════════════ Core ═════════════════════════════
        public static (LpcMaster master, List<LpcBill> bills, List<LpcDetail> details) Parse(Stream stream, string fileName)
        {
            using var doc = PdfDocument.Open(stream);
            var pages = doc.GetPages().ToList();
            if (pages.Count < 3) throw new InvalidOperationException("Not an LPC: expected at least 3 pages");

            string Flat(string s) => Regex.Replace(s, @"\s+", " ").Trim();
            // words joined by a single space (page.Text loses the space at a wrapped line end)
            string PageText(Page p) => Flat(Pua.Replace(string.Join(" ", p.GetWords().Select(w => w.Text)), ""));

            var f1 = PageText(pages[0]);
            var f3 = PageText(pages[2]);
            var f3on = Flat(string.Join(" ", pages.Skip(2).Select(PageText)));
            var all = Flat(string.Join(" ", pages.Select(PageText)));

            // ---------- Page 1 : CURRENT (new) DDO + transfer date ----------
            var serviceId = First(@"\(([A-Z]+\d{4})\)", f1) ?? throw new InvalidOperationException("Service id not found on page 1");
            var name = First(@"([A-Za-z][A-Za-z .]*?)\s*\(" + Regex.Escape(serviceId) + @"\)", f1);
            var lpcNo = First(NB + @"([A-Z]{3,}\d{12})(?!\d)", f1);
            if (lpcNo == null)   // number may be split as "DMEAVBF9401 15072026"
            {
                var tail = First(":\\s*" + Regex.Escape(serviceId) + @"\s*(\d{8})(?!\d)", f1);
                if (tail != null) lpcNo = serviceId + tail;
            }
            var lpcDate = First(D, f1);
            var district = First(@":\s*([A-Z]{3,})" + NA, f1);

            var currentDdo = First(NB + @"(\d{10})" + NA, f1);                       // ← code in yellow (page 1)
            var currentOffice = First(@"ते\s*/\s*\S+\s+(.+?)\s+आहरण", f1);

            var relieving = First(D + @"\s*रोजी", f1);
            if (relieving == null && lpcNo != null && Regex.IsMatch(lpcNo, @"\d{8}$"))
            {
                var s = lpcNo[^8..];                       // LPC no = ServiceId + ddMMyyyy
                relieving = $"{s[..2]}-{s.Substring(2, 2)}-{s.Substring(4, 4)}";
            }
            var designation = First(@"([A-Za-z][A-Za-z ]*?)\s*पदाचा", f1);
            var paidUpto = First(D + @"\s*पयं", f1);
            var basic = First(@"(\d+)/-", f1);
            var nps = First(NB + @"(\d{12})" + NA, f1);
            var gpf = First(NB + @"([A-Z]{2,4}\d{4,})" + NA, f1);

            // ---------- Pages 2–3 extras ----------
            var incr = Regex.Matches(all, @"वेतनवाढ\s*\S+\s*" + D).Select(m => m.Groups[1].Value).ToList();
            var joinedM = Regex.Match(all, D + @"\s*ते\s*\S+\s*" + D);
            var joined = joinedM.Success ? joinedM.Groups[1].Value : null;

            // ---------- Page 3 : EXISTING DDO ----------
            var ex = Regex.Match(f3on, @"(\d{10}),\s*administrative Officer\s*,\s*(.+?)\s*आहरण");
            var existingDdo = ex.Success ? ex.Groups[1].Value : null;
            var existingOffice = ex.Success ? ex.Groups[2].Value.Trim() : null;

            var dm = Regex.Match(f3, @"Feb\d{4}.*?" + D + @".*?" + D);
            var dob = dm.Success ? dm.Groups[1].Value : null;
            var retire = dm.Success ? dm.Groups[2].Value : null;
            var ps = Regex.Match(f3, @"(\d+)\s*\(\s*(S_\d+)\s*\)");
            var payBand = ps.Success ? $"{ps.Groups[1].Value} ({ps.Groups[2].Value})" : null;
            var fyStart = int.TryParse(First(@"Mar(\d{4})\s+to", f3), out var fy) ? fy : 2026;

            var master = new LpcMaster(
                fileName, serviceId, name, designation,
                Dt(dob), Dt(retire), payBand, lpcNo, Dt(lpcDate), district,
                existingDdo, existingOffice, Dt(joined),
                currentDdo, currentOffice, Dt(relieving), Dt(paidUpto),
                decimal.TryParse(basic, out var b0) ? b0 : null,
                incr.Count > 0 ? Dt(incr[0]) : null, incr.Count > 1 ? Dt(incr[1]) : null,
                nps, gpf);

            // ---------- Salary grid ----------
            var cells = ReadGrid(pages.Skip(2).ToList());

            // months that really have data (others only show 0 in Net Pay / "-" elsewhere)
            var active = cells.Where(c => !c.label.Equals("Net Pay", StringComparison.OrdinalIgnoreCase)
                                          && c.text != "-" && decimal.TryParse(c.text.Replace(",", ""), out var v) && v != 0
                                          || BillRows.Contains(c.label) && c.text != "-")
                              .Select(c => c.col).ToHashSet();

            var details = new List<LpcDetail>();
            var billMap = new SortedDictionary<int, Dictionary<string, string>>();

            foreach (var (label, col, text) in cells)
            {
                if (!active.Contains(col)) continue;

                if (BillRows.Contains(label))
                {
                    if (!billMap.TryGetValue(col, out var d)) billMap[col] = d = new(StringComparer.OrdinalIgnoreCase);
                    d[label] = text;
                    continue;
                }
                if (!decimal.TryParse(text.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var amt))
                    continue;   // "-"

                var category = Summary.Contains(label) ? "Summary" : Earnings.Contains(label) ? "Earning" : "Deduction";
                var (mon, yr, mno) = MonthYear(col, fyStart);
                details.Add(new LpcDetail(serviceId, mon, yr, mno, label, category, amt));
            }

            var bills = billMap.Select(kv =>
            {
                var (mon, yr, _) = MonthYear(kv.Key, fyStart);
                string? G(string k) => kv.Value.TryGetValue(k, out var v) ? v : null;
                return new LpcBill(serviceId, mon, yr, G("Voucher No"), Dt(G("Voucher Date")), G("Bill No"), Dt(G("Bill Date")));
            }).ToList();

            return (master, bills, details);
        }

        // ═════════════════════════ Salary grid reader ═════════════════════════
        // 1. "Net Pay" row has 12 numbers → 12 column right-edges
        // 2. horizontal border lines of the table → row bands (fallback: clusters of digits)
        // 3. every digit/comma/slash/dash glyph is dropped into its (band, column) cell and the
        //    cell text is rebuilt from glyph positions  → tightly packed cells such as
        //    "202605002 202606003 202607001" and "09/07/2026 09/07/2026 26/07/2026" are not fused
        // 4. label words (may wrap on 2–3 lines) belong to the band they sit in
        static List<(string label, int col, string text)> ReadGrid(List<Page> gridPages)
        {
            var result = new List<(string, int, string)>();
            double[]? right = null;
            double colW = 0;

            foreach (var page in gridPages)
            {
                var words = page.GetWords().ToList();
                if (right == null)
                {
                    right = FindColumns(words);
                    if (right == null) continue;
                    colW = (right[11] - right[0]) / 11.0;
                }
                double lb = right[0] - colW;          // label column / value columns boundary
                double xMax = right[11] + 2;

                var basicWord = words.FirstOrDefault(w => w.Text == "Basic" && w.BoundingBox.Centroid.X < lb);
                double topLimit = basicWord != null ? basicWord.BoundingBox.Centroid.Y + 6 : double.MaxValue;

                var letters = page.Letters
                    .Where(l => l.Value.Length == 1 && "0123456789,./-".IndexOf(l.Value[0]) >= 0
                                && Cx(l) > lb && Cx(l) <= xMax && Cy(l) <= topLimit)
                    .ToList();

                var bands = GetBands(page, lb, right[11], colW);
                if (bands.Count == 0) bands = BandsFromLetters(letters);

                foreach (var (top, bottom) in bands)
                {
                    var inBand = letters.Where(l => Cy(l) <= top && Cy(l) >= bottom).ToList();
                    if (inBand.Count == 0) continue;

                    var labelWords = words
                        .Where(w => w.BoundingBox.Centroid.X < lb && w.BoundingBox.Centroid.Y <= top && w.BoundingBox.Centroid.Y >= bottom
                                    && !Deva.IsMatch(w.Text) && w.Text != "Remark")
                        .OrderByDescending(w => Math.Round(w.BoundingBox.Centroid.Y / 3))
                        .ThenBy(w => w.BoundingBox.Left)
                        .Select(w => w.Text);
                    var label = Regex.Replace(string.Join(" ", labelWords), @"\s+", " ").Trim();
                    if (label.Length == 0) continue;   // stray numbers (page no., DDO code ...)

                    foreach (var g in inBand.GroupBy(l => ColumnOf(Cx(l), right, colW)).Where(g => g.Key >= 0))
                    {
                        var text = string.Concat(g.OrderBy(Cx).Select(l => l.Value));
                        if (text == "-" || NumRx.IsMatch(text) || DateSlashRx.IsMatch(text))
                            result.Add((label, g.Key, text));
                    }
                }
            }
            return result;
        }

        static double Cx(Letter l) => (l.StartBaseLine.X + l.EndBaseLine.X) / 2.0;
        static double Cy(Letter l) => l.GlyphRectangle.Centroid.Y;

        // PDF y axis points UP → band.top > band.bottom
        static List<(double top, double bottom)> GetBands(Page page, double lb, double xRight, double colW)
        {
            var ys = new List<double>();
            foreach (var path in page.Paths)
                foreach (var sp in path)
                    foreach (var ln in sp.Commands.OfType<PdfSubpath.Line>())
                    {
                        if (Math.Abs(ln.From.Y - ln.To.Y) > 0.5) continue;                 // horizontal only
                        double x1 = Math.Min(ln.From.X, ln.To.X), x2 = Math.Max(ln.From.X, ln.To.X);
                        if (x2 - x1 < colW * 0.8 || x1 > xRight || x2 < lb) continue;      // part of the grid
                        ys.Add(ln.From.Y);
                    }

            var merged = new List<double>();
            foreach (var y in ys.OrderByDescending(v => v))
                if (merged.Count == 0 || merged[^1] - y >= 1.0) merged.Add(y);

            var bands = new List<(double, double)>();
            for (int i = 0; i + 1 < merged.Count; i++)
            {
                double h = merged[i] - merged[i + 1];
                if (h > 5 && h < 80) bands.Add((merged[i], merged[i + 1]));
            }
            return bands;
        }

        static List<(double top, double bottom)> BandsFromLetters(List<Letter> letters)
        {
            var centers = new List<double>();
            foreach (var y in letters.Select(Cy).OrderByDescending(v => v))
                if (centers.Count == 0 || centers[^1] - y > 4) centers.Add(y);
            var bands = new List<(double, double)>();
            for (int i = 0; i < centers.Count; i++)
            {
                double top = i == 0 ? centers[i] + 10 : (centers[i - 1] + centers[i]) / 2;
                double bottom = i == centers.Count - 1 ? centers[i] - 10 : (centers[i] + centers[i + 1]) / 2;
                bands.Add((top, bottom));
            }
            return bands;
        }

        static double[]? FindColumns(List<Word> words)
        {
            foreach (var pay in words.Where(w => w.Text == "Pay"))
            {
                var net = words.FirstOrDefault(w => w.Text == "Net"
                    && Math.Abs(w.BoundingBox.Centroid.Y - pay.BoundingBox.Centroid.Y) < 2
                    && w.BoundingBox.Left < pay.BoundingBox.Left);
                if (net == null) continue;

                var nums = words.Where(w => Math.Abs(w.BoundingBox.Centroid.Y - pay.BoundingBox.Centroid.Y) < 4
                                            && w.BoundingBox.Left > pay.BoundingBox.Right
                                            && Regex.IsMatch(w.Text, @"^\d[\d,]*$"))
                                .OrderBy(w => w.BoundingBox.Right).ToList();
                if (nums.Count == 12) return nums.Select(w => w.BoundingBox.Right).ToArray();
            }
            return null;
        }

        // column i spans (right[i] - colW, right[i] + 2]
        static int ColumnOf(double x, double[] right, double colW)
        {
            for (int i = 0; i < right.Length; i++)
                if (x > right[i] - colW && x <= right[i] + 2) return i;
            return -1;
        }

        // ═════════════════════════════ helpers ═════════════════════════════
        static (string month, int year, int monthNo) MonthYear(int idx, int fyStart)
        {
            var m = Months[idx];
            int year = (m == "Jan" || m == "Feb") ? fyStart + 1 : fyStart;
            return (m, year, DateTime.ParseExact(m, "MMM", CultureInfo.InvariantCulture).Month);
        }

        static string? First(string pattern, string text, int group = 1)
        {
            var m = Regex.Match(text, pattern);
            return m.Success ? m.Groups[group].Value.Trim() : null;
        }

        static DateTime? Dt(string? s) =>
            s != null && DateTime.TryParseExact(s.Replace('/', '-'), "dd-MM-yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

        static DataTable ToTable<T>(string name, IEnumerable<T> items)
        {
            var dt = new DataTable(name);
            var props = typeof(T).GetProperties();
            foreach (var p in props)
                dt.Columns.Add(p.Name, Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType);
            foreach (var item in items)
                dt.Rows.Add(props.Select(p => p.GetValue(item) ?? DBNull.Value).ToArray());
            return dt;
        }

    }

    public record LpcError(string File, string Message);
}
