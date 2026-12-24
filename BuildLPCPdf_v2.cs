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
    public static class BuildLPCPdf_v2
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // (column name in the output, column name in the parsed Master table)
        static readonly (string Output, string Source)[] MasterColumns =
        {
            ("SevarthId", "ServiceId"),
            ("EmployeeName", "EmployeeName"),
            ("Designation", "Designation"),
            ("DateOfBirth", "DateOfBirth"),
            ("ExistingDdoCode", "ExistingDdoCode"),
            ("ExistingOffice", "ExistingOffice"),
            ("JoiningDate", "JoinedExistingOfficeDate"),
            ("CurrentDdoCode", "CurrentDdoCode"),
            ("CurrentOffice", "CurrentOffice"),
            ("TransferDate", "TransferRelievingDate")
        };

        /// <summary>
        /// Table 0 = "Master" (one row per employee), then one month-wise table per SevarthId,
        /// then "Errors" if any PDF failed.
        /// </summary>
        public static DataSet Build(DataSet source)
        {
            var result = new DataSet("LPC_Monthly");

            var parsedMaster = source.Tables["Master"]!;
            var bills = source.Tables["Bills"]!.AsEnumerable().ToList();
            var details = source.Tables["Details"]!.AsEnumerable().ToList();

            // one entry per employee, even if the same PDF was supplied twice
            var employees = parsedMaster.AsEnumerable()
                                        .GroupBy(r => r.Field<string>("ServiceId")!)
                                        .Select(g => g.Last())
                                        .ToList();

            result.Tables.Add(BuildMaster(parsedMaster, employees));

            foreach (var emp in employees)
            {
                string id = emp.Field<string>("ServiceId")!;
                var empDetails = details.Where(r => r.Field<string>("ServiceId") == id).ToList();
                var empBills = bills.Where(r => r.Field<string>("ServiceId") == id).ToList();
                result.Tables.Add(BuildEmployeeTable(id, emp, empDetails, empBills));
            }

            // keep the list of failed PDFs, if any
            if (source.Tables.Contains("Errors"))
                result.Tables.Add(source.Tables["Errors"]!.Copy());

            return result;
        }

        static DataTable BuildMaster(DataTable parsedMaster, List<DataRow> employees)
        {
            var table = new DataTable("Master");
            foreach (var (output, src) in MasterColumns)
                table.Columns.Add(output, parsedMaster.Columns[src]!.DataType);

            foreach (var emp in employees)
                table.Rows.Add(MasterColumns.Select(c => emp[c.Source]).ToArray());

            return table;
        }

        static DataTable BuildEmployeeTable(string serviceId, DataRow master, List<DataRow> details, List<DataRow> bills)
        {
            // ---------- month columns, in calendar order ----------
            var months = details.Select(MonthOfDetail)
                                .Concat(bills.Select(MonthOfBill))
                                .Distinct().OrderBy(m => m).ToList();

            var table = new DataTable(serviceId);
            table.Columns.Add("Type", typeof(string));
            table.Columns.Add("SlNo", typeof(string));
            table.Columns.Add("RowLabel", typeof(string));
            foreach (var m in months)
                table.Columns.Add(m.ToString("MMM-yyyy", Inv), typeof(string));
            table.Columns.Add("Total", typeof(string));

            void AddRow(string slNo, string label, Func<DateTime, string?> value, string total = "", string type = "")
            {
                var row = new List<object> { type, slNo, label };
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

            // ---------- header rows (only what is NOT in the Master table) ----------
            string? Text(string column) => master[column] == DBNull.Value ? null : master[column].ToString();

            AddRow("", "PayLevel", _ => Text("PayBand"));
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
                       total.ToString("0.##", Inv),
                       type: category);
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

