using System.Data;
using System.Globalization;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace EFISupportApp
{
    public class ReadLPCPdf
    {
        // Grid on page 3 is Mar → Feb (header text is garbled Marathi, so use column position)
        static readonly string[] Months = { "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec", "Jan", "Feb" };

        static readonly Regex Pua = new(@"[\uE000-\uF8FF]", RegexOptions.Compiled);   // private-use glyphs
        static readonly Regex Deva = new(@"[\u0900-\u097F]", RegexOptions.Compiled);  // Devanagari
        static readonly Regex NumRx = new(@"^-?\d+(,\d{3})*(\.\d+)?$", RegexOptions.Compiled);
        static readonly Regex DateSlashRx = new(@"^\d{2}/\d{2}/\d{4}$", RegexOptions.Compiled);
        const string D = @"(\d{2}-\d{2}-\d{4})";

        static readonly HashSet<string> Earnings = new(StringComparer.OrdinalIgnoreCase)
        { "Basic", "Dearness Allowance", "House Rent Allowance", "Transport Allowance", "CLA (5th Pay)" };
        static readonly Dictionary<string, string> Summary = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Gross Salary"] = "Gross Salary",
            ["Gross Total"] = "Gross Total",
            ["Total Deduction"] = "Total Deduction",
            ["Net Pay"] = "Net Pay"
        };
        static readonly HashSet<string> BillRows = new(StringComparer.OrdinalIgnoreCase)
        { "Voucher No", "Bill No", "Bill Date", "Voucher Date" };

        // ------------------------------------------------------------------
        public static DataSet ParseToDataSet(IEnumerable<string> pdfPaths)
        {
            var masters = new List<LpcMaster>();
            var details = new List<LpcDetail>();
            var bills = new List<LpcBill>();
            foreach (var p in pdfPaths)
            {
                var (m, d, b) = Parse(p);
                masters.Add(m); details.AddRange(d); bills.AddRange(b);
            }
            var ds = new DataSet("LPC");
            ds.Tables.Add(ToTable("Master", masters));
            ds.Tables.Add(ToTable("Details", details));
            ds.Tables.Add(ToTable("Bills", bills));
            return ds;
        }

        public static (LpcMaster master, List<LpcDetail> details, List<LpcBill> bills) Parse(string path)
        {
            using var doc = PdfDocument.Open(path);
            var pages = doc.GetPages().ToList();
            if (pages.Count < 3) throw new InvalidOperationException($"{path}: expected at least 3 pages");

            string Clean(Page p) => Pua.Replace(p.Text, "");
            string Flat(string s) => Regex.Replace(s, @"\s+", " ");

            var t1 = Clean(pages[0]);
            var f1 = Flat(t1);
            var t3on = string.Join("\n", pages.Skip(2).Select(Clean));
            var f3 = Flat(Clean(pages[2]));
            var all = Flat(string.Join("\n", pages.Select(Clean)));

            // ---------- Page 1 : CURRENT (new) DDO + transfer date ----------
            var serviceId = First(@"\(([A-Z]+\d{4})\)", f1) ?? throw new InvalidOperationException($"{path}: service id not found");
            var name = First(@"([A-Za-z][A-Za-z .]*?)\s*\(" + Regex.Escape(serviceId) + @"\)", f1);
            var lpcNo = First(@"\b([A-Z]{3,}\d{12})\b", f1);
            var lpcDate = First(D, f1);
            var district = First(@":\s*([A-Z]{3,})\b", f1);

            var currentDdo = First(@"\b(\d{10})\b", f1);
            var currentOffice = First(@"ते\s*/\s*\S+\s+(.+?)\s+आहरण", f1);

            // Relieving date: "... पदाचा कार्यभार दिनांक dd-MM-yyyy रोजी"; fallback = ddMMyyyy suffix of LPC no.
            var relieving = First(D + @"\s+रोजी", f1);
            if (relieving == null && lpcNo is { Length: >= 8 })
            {
                var s = lpcNo[^8..];
                relieving = $"{s[..2]}-{s.Substring(2, 2)}-{s.Substring(4, 4)}";
            }
            var designation = First(@"([A-Za-z][A-Za-z ]*?)\s+पदाचा", f1);
            var paidUpto = First(D + @"\s+पयं", f1);
            var basic = First(@"(\d+)/-", f1);
            var nps = First(@"\b(\d{12})\b", f1);
            var gpf = First(@"\b([A-Z]{2,4}\d{4,})\b", f1);

            // ---------- Pages 2–3 extras ----------
            var incr = Regex.Matches(all, @"वेतनवाढ\s*\S+\s*" + D).Select(m => m.Groups[1].Value).ToList();
            var joinedM = Regex.Match(all, D + @"\s*ते\s*\S+\s*" + D);
            var joined = joinedM.Success ? joinedM.Groups[1].Value : null;

            // ---------- Page 3 : EXISTING DDO ----------
            var ex = Regex.Match(t3on, @"(\d{10}),\s*administrative Officer\s*,\s*([^\r\n]+)");
            var existingDdo = ex.Success ? ex.Groups[1].Value : null;
            var existingOffice = ex.Success ? Regex.Replace(ex.Groups[2].Value, @"\s*आहरण.*$", "").Trim() : null;

            var dm = Regex.Match(f3, @"Feb\d{4}.*?" + D + @".*?" + D);
            var dob = dm.Success ? dm.Groups[1].Value : null;
            var retire = dm.Success ? dm.Groups[2].Value : null;
            var ps = Regex.Match(f3, @"(\d+)\s*\(\s*(S_\d+)\s*\)");
            var payBand = ps.Success ? $"{ps.Groups[1].Value} ({ps.Groups[2].Value})" : null;
            var fyStart = int.TryParse(First(@"Mar(\d{4})\s+to", f3), out var fy) ? fy : 2026;

            var master = new LpcMaster(
                Path.GetFileName(path), serviceId, name, designation,
                Dt(dob), Dt(retire), payBand, lpcNo, Dt(lpcDate), district,
                existingDdo, existingOffice, Dt(joined),
                currentDdo, currentOffice, Dt(relieving), Dt(paidUpto),
                decimal.TryParse(basic, out var b0) ? b0 : null,
                incr.Count > 0 ? Dt(incr[0]) : null, incr.Count > 1 ? Dt(incr[1]) : null,
                nps, gpf);

            // ---------- Salary grid ----------
            var cells = ReadGrid(pages.Skip(2).ToList());
            var details = new List<LpcDetail>();
            var billMap = new SortedDictionary<int, Dictionary<string, string>>();

            foreach (var (label, col, text) in cells)
            {
                if (BillRows.Contains(label))
                {
                    if (!billMap.TryGetValue(col, out var d)) billMap[col] = d = new();
                    d[label.ToLowerInvariant()] = text;
                    continue;
                }
                if (!decimal.TryParse(text.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var amt))
                    continue; // "-" cells etc.

                string category, component;
                if (Summary.TryGetValue(label, out var sc)) { category = "Summary"; component = sc; }
                else if (Earnings.Contains(label)) { category = "Earning"; component = label; }
                else { category = "Deduction"; component = label; }   // incl. FA, GPF, I.Tax, NPS ...

                var (mon, yr, mno) = MonthYear(col, fyStart);
                details.Add(new LpcDetail(serviceId, mon, yr, mno, component, category, amt));
            }

            var bills = billMap.Select(kv =>
            {
                var (mon, yr, _) = MonthYear(kv.Key, fyStart);
                kv.Value.TryGetValue("voucher no", out var vn);
                kv.Value.TryGetValue("voucher date", out var vd);
                kv.Value.TryGetValue("bill no", out var bn);
                kv.Value.TryGetValue("bill date", out var bd);
                return new LpcBill(serviceId, mon, yr, vn, Dt(vd), bn, Dt(bd));
            }).ToList();

            return (master, details, bills);
        }

        // ------------------------------------------------------------------
        // Reads the 12-month grid using word coordinates.
        //  • the "Net Pay" row always has 12 numbers (zeros included) → gives the 12 column right-edges
        //  • every other value is assigned to the column that contains it
        //  • row labels (may wrap onto 2 lines) are attached to the nearest value row by Y
        // Rows that spill onto page 4 (e.g. "Voucher Date") are handled with the same column anchors.
        static List<(string label, int col, string text)> ReadGrid(List<Page> gridPages)
        {
            var result = new List<(string, int, string)>();
            double[]? right = null;
            double colW = 0;

            foreach (var page in gridPages)
            {
                var words = page.GetWords().Where(w => !string.IsNullOrWhiteSpace(Pua.Replace(w.Text, ""))).ToList();

                if (right == null)
                {
                    right = FindColumns(words);
                    if (right == null) continue;
                    colW = (right[11] - right[0]) / 11.0;
                }
                double labelBoundary = right[0] - colW;

                // top of grid on this page (header row, DOB line, etc. sit above "Basic")
                var basicWord = words.FirstOrDefault(w => w.Text == "Basic" && w.BoundingBox.Centroid.X < labelBoundary);
                double? topLimit = basicWord != null ? basicWord.BoundingBox.Centroid.Y + 6 : null;

                var vals = words.Where(w => w.BoundingBox.Centroid.X > labelBoundary
                                            && (w.Text == "-" || NumRx.IsMatch(w.Text) || DateSlashRx.IsMatch(w.Text))
                                            && (topLimit == null || w.BoundingBox.Centroid.Y <= topLimit))
                                .OrderByDescending(w => w.BoundingBox.Centroid.Y).ToList();

                // cluster value words into rows by Y
                var rows = new List<List<Word>>();
                foreach (var w in vals)
                {
                    if (rows.Count > 0 && Math.Abs(rows[^1][0].BoundingBox.Centroid.Y - w.BoundingBox.Centroid.Y) < 4)
                        rows[^1].Add(w);
                    else rows.Add(new List<Word> { w });
                }

                var labelWords = words.Where(w => w.BoundingBox.Centroid.X < labelBoundary
                                                  && !Deva.IsMatch(w.Text) && w.Text != "Remark"
                                                  && (topLimit == null || w.BoundingBox.Centroid.Y <= topLimit))
                                      .ToList();

                foreach (var row in rows)
                {
                    double ry = row.Average(w => w.BoundingBox.Centroid.Y);
                    var lw = labelWords.Where(w => Math.Abs(w.BoundingBox.Centroid.Y - ry) < 12)
                                       .OrderByDescending(w => Math.Round(w.BoundingBox.Centroid.Y / 3))
                                       .ThenBy(w => w.BoundingBox.Left)
                                       .Select(w => w.Text);
                    var label = Regex.Replace(string.Join(" ", lw), @"\s+", " ").Trim();
                    if (label.Length == 0) continue;   // stray numbers (page numbers, DDO code, ...)

                    foreach (var w in row)
                    {
                        int col = ColumnOf(w.BoundingBox.Centroid.X, right, colW);
                        if (col >= 0) result.Add((label, col, w.Text));
                    }
                }
            }
            return result;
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

        // Column i spans (right[i] - colW, right[i] + 2]
        static int ColumnOf(double x, double[] right, double colW)
        {
            for (int i = 0; i < right.Length; i++)
                if (x > right[i] - colW && x <= right[i] + 2) return i;
            return -1;
        }

        // ───────────────────────── helpers ─────────────────────────
        static (string month, int year, int monthNo) MonthYear(int idx, int fyStart)
        {
            var m = Months[idx];
            int year = (m == "Jan" || m == "Feb") ? fyStart + 1 : fyStart;
            int monthNo = DateTime.ParseExact(m, "MMM", CultureInfo.InvariantCulture).Month;
            return (m, year, monthNo);
        }

        static string? First(string pattern, string text, int group = 1)
        {
            var m = Regex.Match(text, pattern);
            return m.Success ? m.Groups[group].Value.Trim() : null;
        }

        static DateTime? Dt(string? s) =>
            s != null && DateTime.TryParseExact(s.Replace('/', '-'), "dd-MM-yyyy",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

        // record list → DataTable (nullable aware)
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

    public record LpcMaster(
    string SourceFile, string ServiceId, string? EmployeeName, string? Designation,
    DateTime? DateOfBirth, DateTime? RetirementDate, string? PayBand,
    string? LpcNo, DateTime? LpcDate, string? District,
    string? ExistingDdoCode, string? ExistingOffice, DateTime? JoinedExistingOfficeDate,
    string? CurrentDdoCode, string? CurrentOffice, DateTime? TransferRelievingDate,
    DateTime? PayPaidUpto, decimal? BasicAtTransfer,
    DateTime? LastIncrementDate, DateTime? NextIncrementDate,
    string? NpsNo, string? GpfNo);

    public record LpcDetail(
        string ServiceId, string Month, int Year, int MonthNo,
        string Component, string Category, decimal Amount);

    public record LpcBill(
        string ServiceId, string Month, int Year,
        string? VoucherNo, DateTime? VoucherDate, string? BillNo, DateTime? BillDate);

}
