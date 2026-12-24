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
    public static class BuildLPCPdf
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static DataSet Build(DataSet source)
        {
            var result = new DataSet("LPC_Monthly");

            var masters = source.Tables["Master"]!.AsEnumerable();
            var bills = source.Tables["Bills"]!.AsEnumerable().ToList();
            var details = source.Tables["Details"]!.AsEnumerable().ToList();

            foreach (var emp in masters.GroupBy(r => r.Field<string>("ServiceId")!))
            {
                var empDetails = details.Where(r => r.Field<string>("ServiceId") == emp.Key).ToList();
                var empBills = bills.Where(r => r.Field<string>("ServiceId") == emp.Key).ToList();
                result.Tables.Add(BuildTable(emp.Key, emp.Last(), empDetails, empBills));
            }

            // keep the list of failed PDFs, if any
            if (source.Tables.Contains("Errors"))
                result.Tables.Add(source.Tables["Errors"]!.Copy());

            return result;
        }

        static DataTable BuildTable(string serviceId, DataRow master, List<DataRow> details, List<DataRow> bills)
        {
            // ---------- month columns, in calendar order ----------
            var months = details.Select(MonthOfDetail)
                                .Concat(bills.Select(MonthOfBill))
                                .Distinct().OrderBy(m => m).ToList();

            var table = new DataTable(serviceId);
            table.Columns.Add("SlNo", typeof(string));
            table.Columns.Add("RowLabel", typeof(string));
            foreach (var m in months)
                table.Columns.Add(m.ToString("MMM-yyyy", Inv), typeof(string));
            table.Columns.Add("Total", typeof(string));

            void AddRow(string slNo, string label, Func<DateTime, string?> value, string total = "")
            {
                var row = new List<object> { slNo, label };
                row.AddRange(months.Select(m => (object)(value(m) ?? "")));
                row.Add(total);
                table.Rows.Add(row.ToArray());
            }

            // ---------- amounts by (category, component, month) ----------
            var amounts = details
                .GroupBy(r => (Category: r.Field<string>("Category")!,
                               Component: r.Field<string>("Component")!,
                               Month: MonthOfDetail(r)))
                .ToDictionary(g => g.Key, g => g.First().Field<decimal>("Amount"));

            // merge the row order of all months (a component may be missing in some months)
            var keys = new List<(string Category, string Component)>();
            foreach (var month in details.GroupBy(MonthOfDetail).OrderBy(g => g.Key))
            {
                int pos = 0;
                foreach (var r in month)
                {
                    var key = (r.Field<string>("Category")!, r.Field<string>("Component")!);
                    int index = keys.IndexOf(key);
                    if (index < 0) { keys.Insert(pos, key); index = pos; }
                    pos = index + 1;
                }
            }
            static int Rank(string c) => c == "Earning" ? 0 : c == "Deduction" ? 1 : 2;
            keys = keys.OrderBy(k => Rank(k.Category)).ToList();   // stable sort

            // ---------- header rows ----------
            string? Text(string column) => master[column] == DBNull.Value ? null : master[column].ToString();
            var basicKey = keys.FirstOrDefault(k => k.Category == "Earning" &&
                               k.Component.StartsWith("Basic", StringComparison.OrdinalIgnoreCase));

            AddRow("", "Code", _ => serviceId);
            AddRow("", "Name", _ => Text("EmployeeName"));
            AddRow("", "Designation", _ => Text("Designation"));
            AddRow("", "PayLevel", _ => Text("PayBand"));
            AddRow("", "BasicPay", m => amounts.TryGetValue((basicKey.Category, basicKey.Component, m), out var v)
                                        ? v.ToString("0.##", Inv) : null);
            AddRow("", "GPF/PRAN Number", _ => Text("NpsNo") ?? Text("GpfNo"));

            // ---------- salary rows ----------
            int sl = 1;
            foreach (var (category, component) in keys)
            {
                decimal total = months.Sum(m => amounts.GetValueOrDefault((category, component, m)));

                // NPS Govt Contribution exists in both sections, so mark which one this is
                string label = component.StartsWith("NPS Govt", StringComparison.OrdinalIgnoreCase)
                    ? $"{component} ({(category == "Earning" ? "Earn" : "Ded")})"
                    : component;

                AddRow((sl++).ToString(), label,
                       m => amounts.TryGetValue((category, component, m), out var v) ? v.ToString("0.##", Inv) : "0",
                       total.ToString("0.##", Inv));
            }

            // ---------- voucher / bill rows ----------
            string Bill(DateTime month, string column) => string.Join(", ", bills
                .Where(r => MonthOfBill(r) == month && r[column] != DBNull.Value)
                .Select(r => r[column] is DateTime d ? d.ToString("dd/MM/yyyy", Inv) : r[column].ToString())
                .Distinct());

            AddRow("", "Bill No", m => Bill(m, "BillNo"));
            AddRow("", "Bill Date", m => Bill(m, "BillDate"));
            AddRow("", "Voucher No", m => Bill(m, "VoucherNo"));
            AddRow("", "Voucher Date", m => Bill(m, "VoucherDate"));

            return table;
        }

        static DateTime MonthOfDetail(DataRow r) =>
            new(r.Field<int>("Year"), r.Field<int>("MonthNo"), 1);

        static DateTime MonthOfBill(DataRow r) =>
            new(r.Field<int>("Year"),
                DateTime.ParseExact(r.Field<string>("Month")!, "MMM", Inv).Month, 1);
    }
}

