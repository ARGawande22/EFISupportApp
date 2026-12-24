using EFISupportApp.Models.BankStatement;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using UglyToad.PdfPig.Graphics;

namespace EFISupportApp
{
    public partial class frmSupportApp : Form
    {
        Encrypt_Decrypt _encrypt_Decrypt;
        public string _encryptDecryptVal = string.Empty;

        public frmSupportApp()
        {
            InitializeComponent();
            _encrypt_Decrypt = new Encrypt_Decrypt();
        }

        private void btnEncrypt_Click(object sender, EventArgs e)
        {
            _encryptDecryptVal = string.Empty;
            _encrypt_Decrypt.EncryptDecrypt("Encrypt", txtValue.Text, out _encryptDecryptVal);
            txtEncrypt.Text = _encryptDecryptVal;
        }

        private void btnDecrypt_Click(object sender, EventArgs e)
        {
            _encryptDecryptVal = string.Empty;
            _encrypt_Decrypt.EncryptDecrypt("Decrypt", txtValue.Text, out _encryptDecryptVal);
            txtDecrypt.Text = _encryptDecryptVal;
        }

        private void btnBrowse_Click(object sender, EventArgs e)
        {
            using (OpenFileDialog fileDialog = new OpenFileDialog())
            {
                fileDialog.Filter = "PDF Files (*.pdf)|*.pdf";
                fileDialog.Title = "Select a PDF file";
                if (fileDialog.ShowDialog() == DialogResult.OK)
                {
                    txtPath.Text = fileDialog.FileName;
                    pnlFooter.Enabled = true;
                }
            }
        }

        private void btnPaySlip_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay slip PDF...!");
                return;
            }

            //var employees = ReadPaySlipPDF.Parse(txtPath.Text);
            //var employees = ReadPaySlipPDF1.Parse(txtPath.Text);
            var employees = ReadPaySlipPDF2.Parse(txtPath.Text);
            Console.WriteLine($"Parsed {employees.Count} employee pay slips.\n");

            //foreach (var emp in employees)
            //    emp.Print();

            //var groups = ReadPaySlipPDF.GroupByVoucher(employees);
            //var groups = ReadPaySlipPDF1.GroupByVoucher(employees);
            var groups = ReadPaySlipPDF2.GroupByVoucher(employees);
            Console.WriteLine($"\nGrouped into {groups.Count} voucher/bill runs.\n");

            //foreach (var group in groups)
            //    group.Print();
        }

        private void btnPayBill_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay bill PDF...!");
                return;
            }

            var ds = new ReadPayBillPDF().ExtractFromPdf(txtPath.Text);
            var ds1 = new ReadPayBillPDFv1().ExtractFromPdf(txtPath.Text);
            var ds2 = new ReadPayBillPDFv2().ExtractFromPdf(txtPath.Text);
        }

        private void btnNPS14_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay bill 14% NPS PDF...!");
                return;
            }

            //DataSet ds = ReadPayBillNPS14PerScheduledPDF.ExtractFromPdf(txtPath.Text);
            DataSet ds1 = ReadPayBillNPS14PerScheduledPDFv1.ExtractFromPdf(txtPath.Text);
            DataSet ds2 = ReadPayBillNPS14PerScheduledPDFv2.ExtractFromPdf(txtPath.Text);
            DataSet ds3 = ReadPayBillNPS14PerScheduledPDFv3.ExtractFromPdf(txtPath.Text);
        }

        private void btnNGRec_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay bill NG-Recoveries PDF...!");
                return;
            }

            //DataSet ds = ReadPayBillNGRecoveriesPDF.ExtractFromPdf(txtPath.Text);
            //DataSet ds1 = ReadPayBillNGRecoveriesPDF1.ExtractFromPdf(txtPath.Text);
            //DataSet ds2 = ReadPayBillNGRecoveriesPDF2.ExtractFromPdf(txtPath.Text);
            DataSet ds3 = ReadPayBillNGRecoveriesPDF3.ExtractFromPdf(txtPath.Text);
            DataSet ds4 = ReadPayBillNGRecoveriesPDF4.ExtractFromPdf(txtPath.Text);
            DataSet ds5 = ReadPayBillNGRecoveriesPDF5.ExtractFromPdf(txtPath.Text); //Have issue which not reading those employee have designation more than 1 line
            DataSet ds6 = ReadPayBillNGRecoveriesPDF6.ExtractFromPdf(txtPath.Text);  //Have issue which not reading those employee have designation more than 2 line
            DataSet ds7 = ReadPayBillNGRecoveriesPDF7.ExtractFromPdf(txtPath.Text);  //Fixed Now can read 1Line ,2 line & 3 line designation employee as well as the number
            DataSet ds8 = ReadPayBillNGRecoveriesPDF8.ExtractFromPdf(txtPath.Text);  //Ignoring the designation only reading the Data based on Name & Code
            DataSet ds7_1 = ReadPayBillNGRecoveriesPDF7_1.ExtractFromPdf(txtPath.Text);  //Fixed Now can read 1Line ,2 line & 3 line designation employee as well as the number
            DataSet ds7_2 = ReadPayBillNGRecoveriesPDF7_2.ExtractFromPdf(txtPath.Text);  //Fixed Now can read 1Line ,2 line & 3 line designation employee as well as the number

        }


        private void btnPaybillOuter_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay bill Outer PDF...!");
                return;
            }

            DataSet ds = ReadPayBillOuterPDF.ExtractFromPdf(txtPath.Text);
        }

        private void btnBackStatement_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay bill Bank statement PDF...!");
                return;
            }

            ParsedStatement _parsedStatement = ReadPayBillBankStatement.ExtractFromPdf(txtPath.Text);
        }


        private void btnITReport_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select pay bill Bank statement PDF...!");
                return;
            }

            EmpIncomeTaxReport _parsedIncomeTaxStatement = ReadPayBillITReport.ExtractFromPdf(txtPath.Text);
            List<IncomeTaxEmpDetail1> incomeTaxEmpDetails = ReadPayBillITReport1.ExtractFromPdf(txtPath.Text);
            DataSet ds = ReadPayBillITReport2.ExtractFromPdf(txtPath.Text);
        }

        private void btnSystemId_Click(object sender, EventArgs e)
        {
            frmSystemInfo _frmSystemInfo = new frmSystemInfo();
            _frmSystemInfo.ShowDialog();
        }

        private void btnPayDraw_Click(object sender, EventArgs e)
        {
            if (string.IsNullOrEmpty(txtPath.Text))
            {
                MessageBox.Show("Please select emp pay drawn PDF...!");
                return;
            }
            DataSet ds = ReadEmpPayDrawReport.ExtractFromPdf(txtPath.Text);
            DataSet ds1 = ReadEmpPayDrawReport1.ExtractFromPdf(txtPath.Text);
        }

        private void btnClear_Click(object sender, EventArgs e)
        {
            txtPath.Clear();
            pnlFooter.Enabled = false;
        }

        private void btnCancel_Click(object sender, EventArgs e)
        {
            this.Close();
        }

        private void btnLPC_Click(object sender, EventArgs e)
        {
            //var files = new[] { "D:\\LPCPdfs\\LPC1.pdf", "D:\\LPCPdfs\\LPC2.pdf", "D:\\LPCPdfs\\LPC3.pdf" };
            var files = new[] { "D:\\LPCPdfs\\LPC1.pdf", "D:\\LPCPdfs\\LPC2.pdf", "D:\\LPCPdfs\\LPC3.pdf", "D:\\LPCPdfs\\LPC4.pdf", "D:\\LPCPdfs\\LPC5.pdf", "D:\\LPCPdfs\\LPC6.pdf", "D:\\LPCPdfs\\LPC7.pdf" };
            //var files = new[] { "C:\\Users\\Aru\\AppData\\Local\\Temp\\4601000413\\TransferIn\\DGPDSDM9102_LPC.pdf"
            //                    ,"C:\\Users\\Aru\\AppData\\Local\\Temp\\4601000413\\TransferIn\\DGPMRRM7601_LPC.pdf"
            //                    //,"C:\\Users\\Aru\\AppData\\Local\\Temp\\4601000413\\TransferIn\\DGPNSSM8904_LPC.pdf"
            //                    //,"C:\\Users\\Aru\\AppData\\Local\\Temp\\4601000413\\TransferIn\\DGPRSDM8703_LPC.pdf"
            //                    //,"C:\\Users\\Aru\\AppData\\Local\\Temp\\4601000413\\TransferIn\\DGPSPZF9201_LPC.pdf"
            //                    //,"C:\\Users\\Aru\\AppData\\Local\\Temp\\4601000413\\TransferIn\\DGPTAMM8501_LPC.pdf" 
            //                 };



            DataSet ds = ReadLPCPdf.ParseToDataSet(files);
            //DataSet ds1 = ReadLPCPdf_v1.ParseToDataSet(files);
            //DataSet ds2 = ReadLPCPdf_v2.ParseToDataSet(files);
            //DataSet ds3 = ReadLPCPdf_v3.ParseToDataSet(files);
            DataSet ds4 = ReadLPCPdf_v4.ParseToDataSet(files); // with NPS arrear
            DataSet ds5 = ReadLPCPdf_v5.ParseToDataSet(files); // without NPS arrear


            DataSet finalds = BuildLPCPdf.Build(ds5);
            DataSet finalds1 = BuildLPCPdf_v1.Build(ds5);
            DataSet finalds2 = BuildLPCPdf_v2.Build(ds4);
            DataSet finalds3 = BuildLPCPdf_v3.Build(ds4);

            //DataSet ds3 = ReadLPCPdf_v2.ParseToDataSet("LPC1.pdf");                       // single
            //DataSet ds4 = ReadLPCPdf_v2.ParseToDataSet("LPC1.pdf", "LPC2.pdf", "LPC3.pdf"); // multiple
            //DataSet ds5 = ReadLPCPdf_v2.ParseToDataSet(@"D:\LPCPdfs");                        // every *.pdf in a folder
            //DataSet ds6 = ReadLPCPdf_v2.ParseToDataSet(stream, "upload.pdf");

            DataTable master = ds.Tables["Master"]!;   // one row per LPC (existing DDO, current DDO, transfer date ...)
            DataTable details = ds.Tables["Details"]!;  // one row per employee / month / component
            DataTable bills = ds.Tables["Bills"]!;
        }
    }
}
