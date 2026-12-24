using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig;

namespace EFISupportApp
{
    public class ReadLPCPdf_v5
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

            var masters = new List<LpcMaster1>();
            var bills = new List<LpcBill1>();
            var details = new List<LpcDetail1>();
            var errors = new List<LpcError1>();

            foreach (var f in files)
            {
                try
                {
                    var (m, b, d) = Parse(f);
                    masters.Add(m); bills.AddRange(b); details.AddRange(d);
                }
                catch (Exception ex)   // one bad PDF must not stop the batch
                {
                    errors.Add(new LpcError1(Path.GetFileName(f), ex.Message));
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

        static DataSet Build(List<LpcMaster1> m, List<LpcBill1> b, List<LpcDetail1> d, List<LpcError1> e)
        {
            var ds = new DataSet("LPC");
            ds.Tables.Add(ToTable("Master", m));
            ds.Tables.Add(ToTable("Bills", b.Distinct().ToList()));      // table #2
            ds.Tables.Add(ToTable("Details", d.Distinct().ToList()));
            if (e.Count > 0) ds.Tables.Add(ToTable("Errors", e));
            return ds;
        }

        public static (LpcMaster1 master, List<LpcBill1> bills, List<LpcDetail1> details) Parse(string path)
        {
            using var fs = File.OpenRead(path);
            return Parse(fs, Path.GetFileName(path));
        }

        // ═════════════════════════════ Core ═════════════════════════════
        public static (LpcMaster1 master, List<LpcBill1> bills, List<LpcDetail1> details) Parse(Stream stream, string fileName)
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
            // "4601000450, Accounts Officer , Commissioner Of Police Nagpur City आहरण ..."
            // the DDO designation differs per office (Accounts Officer / Office Superintendent /
            // Police Inspector- Unarmed ...) so it is NOT hard-coded: code , designation , office name
            var ex = Regex.Match(f3on, @"(\d{10})\s*,\s*([^,]+?)\s*,\s*(.+?)\s*आहरण");
            var existingDdo = ex.Success ? ex.Groups[1].Value : null;
            var existingOffice = ex.Success ? ex.Groups[3].Value.Trim() : null;
            if (existingDdo == null)   // mandatory key → report the file in the Errors table instead of a silent blank
                throw new InvalidOperationException("Existing DDO code not found on page 3");

            var dm = Regex.Match(f3, @"Feb\d{4}.*?" + D + @".*?" + D);
            var dob = dm.Success ? dm.Groups[1].Value : null;
            var retire = dm.Success ? dm.Groups[2].Value : null;
            var ps = Regex.Match(f3, @"(\d+)\s*\(\s*(S_\d+)\s*\)");
            var payBand = ps.Success ? $"{ps.Groups[1].Value} ({ps.Groups[2].Value})" : null;
            var fyStart = int.TryParse(First(@"Mar(\d{4})\s+to", f3), out var fy) ? fy : 2026;

            var master = new LpcMaster1(
                fileName, serviceId, name, designation,
                Dt(dob), Dt(retire), payBand,
                Dt(joined), existingDdo, existingOffice,
                currentDdo, currentOffice, Dt(relieving),
                lpcNo, Dt(lpcDate), district,
                nps, gpf, Dt(paidUpto),
                decimal.TryParse(basic, out var b0) ? b0 : null,
                incr.Count > 0 ? Dt(incr[0]) : null, incr.Count > 1 ? Dt(incr[1]) : null);

            // ---------- Salary grid ----------
            var cells = ReadGrid(pages.Skip(2).ToList());

            // ---- classify every grid row by POSITION (no fixed component names) ----
            //   rows before the first total        → Earning
            //   Gross Salary / Gross Total / Total Deduction / Net Pay → Summary
            //   rows between Gross Salary and Total Deduction          → Deduction
            //   rows after Net Pay                 → Reference (voucher / bill info)
            var orderedLabels = cells.Select(c => c.label).Distinct().ToList();
            var kinds = ClassifyRows(orderedLabels);

            // months that really have data (empty months only show 0 in Net Pay and "-" elsewhere)
            var active = cells.Where(c => (kinds[c.label] == RowKind.Earning || kinds[c.label] == RowKind.Deduction)
                                          && decimal.TryParse(c.text.Replace(",", ""), out var v) && v != 0)
                              .Select(c => c.col).ToHashSet();

            var details = new List<LpcDetail1>();
            var billMap = new SortedDictionary<int, Dictionary<string, string>>();

            foreach (var (label, col, text) in cells)
            {
                if (!active.Contains(col)) continue;
                var kind = kinds[label];

                if (kind == RowKind.Reference)
                {
                    var key = ReferenceKey(label);
                    if (key == null) continue;                       // unknown reference row → ignored
                    if (!billMap.TryGetValue(col, out var d)) billMap[col] = d = new();
                    d[key] = text;
                    continue;
                }
                if (!decimal.TryParse(text.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var amt))
                    continue;   // "-"

                var (mon, yr, mno) = MonthYear(col, fyStart);
                details.Add(new LpcDetail1(serviceId, mon, yr, mno, label, kind.ToString(), amt));
            }

            // ---- NPS Govt (employer) contribution: printed on page 1 only for NPS employees ----
            // Added to BOTH Earning and Deduction (it is paid by govt and credited to the employee's PRAN).
            // Page 1 gives the latest-month amount; earlier months with a different Basic+DA use NpsGovtRate (14%) of (Basic+DA).
            // page 1 can list several "NPS Govt Contri" amounts: the regular monthly one + one per arrear (ARR) row
            var npsGovtAmounts = Regex.Matches(f1, @"NPS Govt Contri(?:bution)?\s*(\d+)\s*/-")
                                      .Select(m => decimal.Parse(m.Groups[1].Value)).Distinct().ToList();
            bool isNps = nps != null || npsGovtAmounts.Count > 0;
            if (isNps && !details.Any(x => x.Component.StartsWith("NPS Govt", StringComparison.OrdinalIgnoreCase)))
            {
                var earningLabels = orderedLabels.Where(l => kinds[l] == RowKind.Earning).ToList();
                var basicLabel = earningLabels.FirstOrDefault(l => LpcSettings.BasicLabel.IsMatch(l)) ?? earningLabels.FirstOrDefault();
                var daLabel = earningLabels.FirstOrDefault(l => LpcSettings.DearnessLabel.IsMatch(l));
                decimal Get(int y, int m, string? comp) =>
                    comp == null ? 0 : details.Where(x => x.Year == y && x.MonthNo == m && x.Component == comp).Select(x => x.Amount).FirstOrDefault();
                decimal BaseDa(int y, int m) => Get(y, m, basicLabel) + Get(y, m, daLabel);

                var months = details.Select(x => (x.Year, x.MonthNo, x.Month)).Distinct()
                                    .OrderBy(x => x.Year).ThenBy(x => x.MonthNo).ToList();
                if (months.Count > 0)
                {
                    var last = months[^1];
                    decimal lastBase = BaseDa(last.Year, last.MonthNo);

                    // regular amount = the one equal to rate × (Basic+DA) of the last month, otherwise the biggest;
                    // the remaining amounts belong to arrear rows, which are paid in the last month
                    decimal calcLast = Math.Round(lastBase * LpcSettings.NpsGovtRate, 0, MidpointRounding.AwayFromZero);
                    decimal? pageAmt = npsGovtAmounts.Count == 0 ? null
                                     : npsGovtAmounts.Contains(calcLast) ? calcLast : npsGovtAmounts.Max();
                    //var arrears = npsGovtAmounts.Where(a => a != pageAmt).ToList();  Required it NPS Arrear
                    foreach (var (y, mno, mon) in months)
                    {
                        decimal bd = BaseDa(y, mno);
                        decimal? amt = (pageAmt != null && bd == lastBase) ? pageAmt
                                     : bd > 0 ? Math.Round(bd * LpcSettings.NpsGovtRate, 0, MidpointRounding.AwayFromZero)
                                     : pageAmt;
                        if (amt == null) continue;
                        details.Add(new LpcDetail1(serviceId, mon, y, mno, "NPS Govt Contribution", "Earning", amt.Value));
                        details.Add(new LpcDetail1(serviceId, mon, y, mno, "NPS Govt Contribution", "Deduction", amt.Value));
                        //if (y == last.Year && mno == last.MonthNo)
                        //    foreach (var a in arrears)
                        //    {
                        //        details.Add(new LpcDetail1(serviceId, mon, y, mno, "NPS Govt Contribution ARR", "Earning", a));
                        //        details.Add(new LpcDetail1(serviceId, mon, y, mno, "NPS Govt Contribution ARR", "Deduction", a));
                        //    }
                    }
                }
            }

            // order: month, then Earning → Deduction → Summary, keeping the PDF row order inside each group
            static int Rank(string c) => c == "Earning" ? 0 : c == "Deduction" ? 1 : 2;
            details = details.Select((d, i) => (d, i))
                             .OrderBy(x => x.d.Year).ThenBy(x => x.d.MonthNo)
                             .ThenBy(x => Rank(x.d.Category)).ThenBy(x => x.i)
                             .Select(x => x.d).ToList();

            var bills = billMap.Select(kv =>
            {
                var (mon, yr, _) = MonthYear(kv.Key, fyStart);
                string? G(string k) => kv.Value.TryGetValue(k, out var v) ? v : null;
                return new LpcBill1(serviceId, mon, yr, G("Bill No"), G("Voucher No"), Dt(G("Voucher Date")), Dt(G("Bill Date")));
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

            // The 12 columns sit at the same x on every page, but the "Net Pay" row (12 numbers) can be on
            // page 3 or on page 4 (the table breaks at a different row in every LPC) → look at all pages first.
            foreach (var pg in gridPages)
            {
                right = FindColumns(pg.GetWords().ToList());
                if (right != null) break;
            }
            if (right == null) return result;
            colW = (right[11] - right[0]) / 11.0;

            foreach (var page in gridPages)
            {
                var words = page.GetWords().ToList();
                double lb = right[0] - colW;          // label column / value columns boundary
                double xMax = right[11] + 2;
                // page that holds the start of the table (first row label) or the Net Pay row
                bool gridPage = FindColumns(words) != null
                                || words.Any(w => LpcSettings.FirstRowLabel.IsMatch(w.Text) && w.BoundingBox.Centroid.X < lb);

                var basicWord = words.FirstOrDefault(w => LpcSettings.FirstRowLabel.IsMatch(w.Text) && w.BoundingBox.Centroid.X < lb);
                double topLimit = basicWord != null ? basicWord.BoundingBox.Centroid.Y + 6 : double.MaxValue;

                var letters = page.Letters
                    .Where(l => l.Value.Length == 1 && "0123456789,./-".IndexOf(l.Value[0]) >= 0
                                && Cx(l) > lb && Cx(l) <= xMax && Cy(l) <= topLimit)
                    .ToList();

                var bands = GetBands(page, lb, right[11], colW);
                if (bands.Count == 0)
                {
                    if (!gridPage) continue;          // continuation page (page 4) without table lines → nothing to read
                    bands = BandsFromLetters(letters);
                }

                foreach (var (top, bottom) in bands)
                {
                    var inBand = letters.Where(l => Cy(l) <= top && Cy(l) >= bottom).ToList();
                    if (inBand.Count == 0) continue;

                    var labelWords = words
                        .Where(w => w.BoundingBox.Centroid.X < lb && w.BoundingBox.Centroid.Y <= top && w.BoundingBox.Centroid.Y >= bottom
                                    && !Deva.IsMatch(w.Text))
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

        // The only row that always has all 12 month cells filled is "Net Pay" (0 for empty months).
        // So: find a text line with exactly 12 evenly spaced numbers – no label needed.
        static double[]? FindColumns(List<Word> words)
        {
            var nums = words.Where(w => Regex.IsMatch(w.Text, @"^\d[\d,]*$"))
                            .OrderByDescending(w => w.BoundingBox.Centroid.Y).ToList();
            int i = 0;
            while (i < nums.Count)
            {
                double y0 = nums[i].BoundingBox.Centroid.Y;
                var row = new List<Word>();
                while (i < nums.Count && Math.Abs(nums[i].BoundingBox.Centroid.Y - y0) < 3) row.Add(nums[i++]);
                if (row.Count != 12) continue;

                var r = row.Select(w => w.BoundingBox.Right).OrderBy(v => v).ToArray();
                double mean = (r[11] - r[0]) / 11.0;
                if (mean > 10 && Enumerable.Range(1, 11).All(k => Math.Abs((r[k] - r[k - 1]) - mean) < mean * 0.25))
                    return r;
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

        // ═════════════════════════════ row classification ═════════════════════════════
        enum RowKind { Earning, Deduction, Summary, Reference }

        static Dictionary<string, RowKind> ClassifyRows(IEnumerable<string> labelsInOrder)
        {
            var map = new Dictionary<string, RowKind>(StringComparer.OrdinalIgnoreCase);
            var state = RowKind.Earning;
            foreach (var l in labelsInOrder)
            {
                if (map.ContainsKey(l)) continue;
                if (state == RowKind.Reference) { map[l] = RowKind.Reference; continue; }

                if (LpcSettings.NetPay.IsMatch(l)) { map[l] = RowKind.Summary; state = RowKind.Reference; }
                else if (LpcSettings.GrossSalary.IsMatch(l)) { map[l] = RowKind.Summary; state = RowKind.Deduction; } // e.g. FA sits here and reduces the gross
                else if (LpcSettings.GrossTotal.IsMatch(l)) { map[l] = RowKind.Summary; state = RowKind.Deduction; }
                else if (LpcSettings.TotalDeduction.IsMatch(l)) { map[l] = RowKind.Summary; }
                else map[l] = state;
            }
            return map;
        }

        static string? ReferenceKey(string label) =>
            LpcSettings.VoucherNo.IsMatch(label) ? "Voucher No" :
            LpcSettings.VoucherDate.IsMatch(label) ? "Voucher Date" :
            LpcSettings.BillNo.IsMatch(label) ? "Bill No" :
            LpcSettings.BillDate.IsMatch(label) ? "Bill Date" : null;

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

    /// <summary>
    /// The ONLY place with fixed wording. Salary components (Basic, DA, HRA, FA, GPF, I.Tax, new allowances ...)
    /// are NOT listed anywhere – they are classified by their position in the table.
    /// If the form template ever renames a total row, change the pattern here.
    /// </summary>
    //public static class LpcSettings
    //{
    //    const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    //    // total / structure rows of the pay table
    //    public static Regex GrossSalary { get; set; } = new(@"^\s*Gross\s+Salary\s*$", O);
    //    public static Regex GrossTotal { get; set; } = new(@"^\s*Gross\s+Total\s*$", O);
    //    public static Regex TotalDeduction { get; set; } = new(@"^\s*Total\s+Deduction\s*$", O);
    //    public static Regex NetPay { get; set; } = new(@"^\s*Net\s+Pay\s*$", O);

    //    // reference rows printed under Net Pay
    //    public static Regex VoucherNo { get; set; } = new(@"\bvoucher\b.*\bno\b", O);
    //    public static Regex VoucherDate { get; set; } = new(@"\bvoucher\b.*\bdate\b", O);
    //    public static Regex BillNo { get; set; } = new(@"\bbill\b.*\bno\b", O);
    //    public static Regex BillDate { get; set; } = new(@"\bbill\b.*\bdate\b", O);

    //    // used only for the NPS Govt contribution calculation
    //    public static Regex BasicLabel { get; set; } = new(@"^\s*Basic", O);
    //    public static Regex DearnessLabel { get; set; } = new(@"Dearness|^\s*DA\s*$", O);
    //    public static decimal NpsGovtRate { get; set; } = 0.14m;

    //    // first word of the first data row – only used to ignore text above the grid
    //    public static Regex FirstRowLabel { get; set; } = new(@"^Basic", O);
    //}
}

