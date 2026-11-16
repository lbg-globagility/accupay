using AccuPay.Core.Entities;
using AccuPay.Core.Interfaces;
using AccuPay.CrystalReports;
using GlobagilityShared.EmailSender;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.ServiceProcess;
using System.Threading.Tasks;
using System.Timers;

namespace AccupayWindowsService
{
    // Steps to install the windows service to client
    // 1. Build the project
    // 2. Compress the files in the AccupayWindowsService\bin\Debug (except for the Payslip and Logs folders)
    // 3. Paste the zip file to clients server
    // 4. Open command prompt in server as Administrator and type `cd C:\Windows\Microsoft.NET\Framework\v4.0.30319`
    // 5. Before installing the service, make sure to stop the service if it is running and uninstall it by typing `installUtil /u {path to .exe}\AccupayWindowsService.exe` ex. installUtil /u C:\AccupayWindowsService\AccupayWindowsService.exe
    // 6. Then install the service installUtil {path to .exe}\AccupayWindowsService.exe` ex. installUtil C:\AccupayWindowsService\AccupayWindowsService.exe
    // 7. Make sure the service is started.

    //  TYPE THE COMMANDS BELOW ON COMMAND PROMPT AS ADMINISTRATOR TO INSTALL (Only use the command if there is already an existing AccupayWindowsService installed.)
    //  cd C:\Windows\Microsoft.NET\Framework\v4.0.30319
    //  installUtil /u C:\AccupayWindowsService\AccupayWindowsService.exe
    //  installUtil C:\AccupayWindowsService\AccupayWindowsService.exe
    //
    // Dont forget to start the service!

    // If there are errors in installing this to Windows Service, try to run this from Visual Studio. It will show the errors if there is any. If there
    // is not, it will just say 'Cannot start service from the command line or a debugger.' and that means that there is no error in trying to start the service.

    public partial class EmailService : ServiceBase
    {
        private Timer _emailTimer;
        private EmailSender _emailSender;
        private CcEmailSender _ccEmailSender;
        private EmailConfig _emailConfig;

        private const string PayslipsFolderName = "Payslips";
        private const string DailyAttendanceReportsFolderName = "DailyAttendanceReports";
        private const string AccessOffshoringPayslipsFolderName = "AccessOffshoringPayslips";
        private const string LogsFolderName = "Logs";

        private readonly IServiceScopeFactory _serviceScopeFactory;

        public EmailService(IServiceScopeFactory serviceScopeFactory)
        {
            InitializeComponent();

            _emailTimer = new Timer();
            _emailConfig = new EmailConfig();
            _emailSender = new EmailSender(_emailConfig);
            _ccEmailSender = new CcEmailSender(_emailConfig);
            _serviceScopeFactory = serviceScopeFactory;
        }

        protected override void OnStart(string[] args)
        {
            var appVersion = ConfigurationManager.AppSettings["appVersion"];
            WriteToFile($"Service has started. [version {appVersion}]");
            //Interval in miliseconds
            _emailTimer.Elapsed += new ElapsedEventHandler(OnElapsedTimeEmail);
            _emailTimer.Interval = 30000;
            _emailTimer.Enabled = true;
        }

        protected override void OnStop()
        {
            WriteToFile("Service has stopped.");
        }

        private async void OnElapsedTimeEmail(object source, ElapsedEventArgs e)
        {
            using (var serviceScope = _serviceScopeFactory.CreateScope())
            {
                var repository = serviceScope.ServiceProvider.GetRequiredService<IPaystubEmailRepository>();
                var dataservice = serviceScope.ServiceProvider.GetRequiredService<IPaystubEmailDataService>();
                var payslipBuilder = serviceScope.ServiceProvider.GetRequiredService<IPayslipBuilder>();
                var dailyAttendanceReportBuilder = serviceScope.ServiceProvider.GetRequiredService<IDailyAttendanceReport>();
                var accessOffshoringPayslipBuilder = serviceScope.ServiceProvider.GetRequiredService<IAccessOffshoringPayslip>();
                var systemOwnerService = serviceScope.ServiceProvider.GetRequiredService<ISystemOwnerService>();

                await ExecuteSendEmail(repository, dataservice, payslipBuilder, dailyAttendanceReportBuilder, accessOffshoringPayslipBuilder, systemOwnerService);
            }
        }

        private async Task ExecuteSendEmail(
            IPaystubEmailRepository repository,
            IPaystubEmailDataService dataService,
            IPayslipBuilder payslipBuilder,
            IDailyAttendanceReport dailyAttendanceReportBuilder,
            IAccessOffshoringPayslip accessOffshoringPayslipBuilder,
            ISystemOwnerService systemOwnerService)
        {
            PaystubEmail paystubEmail = null;

            try
            {
                WriteToFile("--OnElapsedTimeEmail--");

                paystubEmail = repository.FirstOnQueueWithPaystubDetails();
                if (paystubEmail == null)
                {
                    WriteToFile("No queued email.");
                    return;
                }
                else
                {
                    await dataService.SetStatusToProcessing(paystubEmail.RowID);
                }

                var paystubEmailLog = $"[paystubId: {paystubEmail.Paystub?.RowID}]";
                var errorTitle = $"[Error] {paystubEmailLog}";

                var currentPayPeriod = paystubEmail.Paystub?.PayPeriod;
                var employeeId = paystubEmail.Paystub?.Employee?.RowID;
                var employee = paystubEmail.Paystub?.Employee;
                var organizationId = paystubEmail.Paystub?.OrganizationID;

                if (!(await Validate(paystubEmail, errorTitle, currentPayPeriod, employeeId, employee, organizationId, dataService)))
                {
                    return;
                }

                DateTime payDate = GetPayDate(currentPayPeriod);

                if (paystubEmail.Type == PaystubEmail.TypeDailyAttendanceReport)
                {
                    await SendDailyAttendanceReportEmail(
                        dailyAttendanceReportBuilder,
                        paystubEmail,
                        paystubEmailLog,
                        payDate,
                        employee,
                        organizationId.Value,
                        currentPayPeriod.RowID.Value,
                        dataService);
                }
                else if (paystubEmail.Type == PaystubEmail.TypeAccessOffshoringPayslip)
                {
                    await SendAccessOffshoringPayslipEmail(
                        accessOffshoringPayslipBuilder,
                        dailyAttendanceReportBuilder,
                        paystubEmail,
                        paystubEmailLog,
                        payDate,
                        employee,
                        organizationId.Value,
                        currentPayPeriod.RowID.Value,
                        dataService);
                }
                else
                {
                    await SendPayslipEmail(
                        payslipBuilder,
                        paystubEmail,
                        paystubEmailLog,
                        errorTitle,
                        payDate,
                        employee,
                        employeeId.Value,
                        currentPayPeriod.RowID.Value,
                        systemOwnerService,
                        dataService);
                }
            }
            catch (Exception ex)
            {
                // EF wraps the real DB error (unknown column, data too long, ...) in an inner exception.
                var rootMessage = ex.GetBaseException().Message;

                WriteToFile(ex.Message);
                if (rootMessage != ex.Message) WriteToFile($"Inner exception: {rootMessage}");
                WriteToFile(ex.StackTrace);

                if (paystubEmail != null)
                {
                    string validationErrorMessage = $"[System Error] {rootMessage}";
                    await dataService.SetStatusToFailed(paystubEmail.RowID, validationErrorMessage);
                }
            }
        }

        private async Task SendPayslipEmail(
            IPayslipBuilder payslipBuilder,
            PaystubEmail paystubEmail,
            string paystubEmailLog,
            string errorTitle,
            DateTime payDate,
            Employee employee,
            int employeeId,
            int payPeriodId,
            ISystemOwnerService systemOwnerService,
            IPaystubEmailDataService dataService)
        {
            var employeeIds = new int[] { employeeId };

            var builder = await payslipBuilder.CreateReportDocumentAsync(
                payPeriodId: payPeriodId,
                isActual: paystubEmail.IsActual,
                employeeIds: employeeIds);

            if (builder.CheckIfEmployeeExists(employeeId) == false)
            {
                var validationErrorMessage = $"{errorTitle} Cannot find employee in the payslip report datatable.";
                WriteToFile(validationErrorMessage);
                await dataService.SetStatusToFailed(paystubEmail.RowID, validationErrorMessage);
                return;
            }

            var employeeNumber = employee.EmployeeNo ?? "";
            var fileName = $"Payslip-{payDate:yyyy-MM-dd}-{employeeNumber}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.pdf";
            var pdfFile = CreatePDF(builder, employee.BirthDate, fileName);

            await SendEmail(paystubEmail, paystubEmailLog, payDate, employee.EmailAddress, pdfFile, fileName, systemOwnerService, dataService);
        }

        private async Task SendDailyAttendanceReportEmail(
            IDailyAttendanceReport dailyAttendanceReportBuilder,
            PaystubEmail paystubEmail,
            string paystubEmailLog,
            DateTime payDate,
            Employee employee,
            int organizationId,
            int payPeriodId,
            IPaystubEmailDataService dataService)
        {
            var employeeNumber = employee.EmployeeNo ?? "";
            var fileName = $"DailyAttendanceReport-{payDate:yyyy-MM-dd}-{employeeNumber}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.xlsx";

            var saveFolderPath = GetOrCreateDirectory(DailyAttendanceReportsFolderName);
            var filePath = Path.Combine(saveFolderPath, fileName);

            await dailyAttendanceReportBuilder.CreateReport(
                organizationId: organizationId,
                payPeriodId: payPeriodId,
                employeeIds: new int[] { employee.RowID.Value },
                saveFilePath: filePath);

            var cutoffDate = payDate.ToString("MMMM d, yyyy");

            var subject = $"Daily Attendance Report for {cutoffDate}";

            var body = $"Please see attached Daily Attendance Report for {cutoffDate}." +
                $"\n\n" +
                $"Thank you," +
                $"\n" +
                $"HRD";

            var attachments = new string[] { filePath };

            WriteToFile($"{paystubEmailLog} Sending...");

            SendWithCc(employee.EmailAddress, _emailConfig.DailyAttendanceReportCcEmails, subject, body, attachments, paystubEmailLog);

            await FinishAfterSentAsync(dataService, paystubEmail.RowID, fileName, employee.EmailAddress);
        }

        private async Task SendAccessOffshoringPayslipEmail(
            IAccessOffshoringPayslip accessOffshoringPayslipBuilder,
            IDailyAttendanceReport dailyAttendanceReportBuilder,
            PaystubEmail paystubEmail,
            string paystubEmailLog,
            DateTime payDate,
            Employee employee,
            int organizationId,
            int payPeriodId,
            IPaystubEmailDataService dataService)
        {
            var employeeNumber = employee.EmployeeNo ?? "";
            var fileName = $"Payslip-{payDate:yyyy-MM-dd}-{employeeNumber}-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.xlsx";

            var saveFolderPath = GetOrCreateDirectory(AccessOffshoringPayslipsFolderName);
            var filePath = Path.Combine(saveFolderPath, fileName);

            var employeeIds = new int[] { employee.RowID.Value };

            await accessOffshoringPayslipBuilder.CreateReport(
                organizationId: organizationId,
                payPeriodId: payPeriodId,
                employeeIds: employeeIds,
                saveFilePath: filePath);

            // append the timesheet (daily attendance report) as a new sheet in the same workbook
            await dailyAttendanceReportBuilder.CreateReport(
                organizationId: organizationId,
                payPeriodId: payPeriodId,
                employeeIds: employeeIds,
                saveFilePath: filePath,
                sheetNameSuffix: " - Timesheet");

            var cutoffDate = payDate.ToString("MMMM d, yyyy");

            var subject = $"Payslip for {cutoffDate}";

            var body = $"Please see attached payslip and timesheet for {cutoffDate}." +
                $"\n\n" +
                $"Thank you," +
                $"\n" +
                $"HRD";

            var attachments = new string[] { filePath };

            WriteToFile($"{paystubEmailLog} Sending...");

            SendWithCc(employee.EmailAddress, _emailConfig.PayslipCcEmails, subject, body, attachments, paystubEmailLog);

            await FinishAfterSentAsync(dataService, paystubEmail.RowID, fileName, employee.EmailAddress);
        }

        // Moves the queued email to history once it has been sent. The email is already delivered at
        // this point, so a failure here is flagged as such; otherwise it looks like a send failure and
        // someone may queue it again, sending a duplicate.
        private async Task FinishAfterSentAsync(
            IPaystubEmailDataService dataService,
            int paystubEmailId,
            string fileName,
            string emailAddress)
        {
            try
            {
                await dataService.Finish(paystubEmailId, fileName, emailAddress);
            }
            catch (Exception ex)
            {
                throw new Exception(
                    $"Email was sent to {emailAddress} but saving the email history failed: {ex.GetBaseException().Message}",
                    ex);
            }
        }

        private void SendWithCc(
            string emailAddress,
            IReadOnlyList<string> ccAddresses,
            string subject,
            string body,
            string[] attachments,
            string paystubEmailLog)
        {
            if (ccAddresses == null || ccAddresses.Count == 0)
            {
                _emailSender.SendEmail(emailAddress, subject, body, attachments);

                WriteToFile($"{paystubEmailLog} Email Sent! [Email address: {emailAddress}]");
                return;
            }

            _ccEmailSender.SendEmail(emailAddress, ccAddresses, subject, body, attachments);

            WriteToFile($"{paystubEmailLog} Email Sent! [Email address: {emailAddress}] [CC: {string.Join(", ", ccAddresses)}]");
        }

        private async Task<bool> Validate(
            PaystubEmail paystubEmail,
            string errorTitle,
            PayPeriod currentPayPeriod,
            int? employeeId,
            Employee employee,
            int? organizationId,
            IPaystubEmailDataService dataService)
        {
            string validationErrorMessage = GetErrorMessage(
                errorTitle,
                currentPayPeriod,
                employeeId,
                organizationId);

            if (string.IsNullOrWhiteSpace(validationErrorMessage) == false)
            {
                WriteToFile(validationErrorMessage);
                await dataService.SetStatusToFailed(paystubEmail.RowID, validationErrorMessage);
                return false;
            }

            if (string.IsNullOrWhiteSpace(employee.EmailAddress))
            {
                validationErrorMessage = $"{errorTitle} Email address is null or empty.";
                WriteToFile(validationErrorMessage);
                await dataService.SetStatusToFailed(paystubEmail.RowID, validationErrorMessage);
                return false;
            }

            return true;
        }

        private DateTime GetPayDate(PayPeriod currentPayPeriod)
        {
            // only supports semi-monthly. no weekly
            var currentMonth = new DateTime(currentPayPeriod.Year, currentPayPeriod.Month, 1);
            var day = currentPayPeriod.IsFirstHalf ? 15 : currentMonth.AddMonths(1).AddDays(-1).Day;

            return new DateTime(currentMonth.Year, currentMonth.Month, day);
        }

        private string CreatePDF(
            IPayslipBuilder payslipBuilder,
            DateTime birthDate,
            string fileName)
        {
            string saveFolderPath = GetOrCreateDirectory(PayslipsFolderName);

            string password = birthDate.ToString("MMddyyyy");

            IPayslipBuilder builder = (IPayslipBuilder)payslipBuilder.GeneratePDF(saveFolderPath, fileName);
            builder.AddPdfPassword(password);

            return builder.GetPDF();
        }

        private async Task SendEmail(
            PaystubEmail paystubEmail,
            string paystubEmailLog,
            DateTime payDate,
            string emailAddress,
            string pdfFile,
            string fileName,
            ISystemOwnerService systemOwnerService,
            IPaystubEmailDataService dataService)
        {
            var cutoffDate = payDate.ToString("MMMM d, yyyy");

            var subject = $"Payslip for {cutoffDate}";

            var body = $"Please see attached payslip for {cutoffDate}. " +
                $"\n\n" +
                $"Your payslip is password-protected to ensure the security of your account. The default password is your date of birth with the following format mmddyyyy. For example, if your birthday is February 2, 1988, your password is \"02021988\"";

            if (systemOwnerService.GetCurrentSystemOwner() == SystemOwner.Cinema2000)
            {
                body += $"\n\n" +
                $"Kindly contact the Human Resources Dept. at 571-2000 local 102 or e-mail at {ConfigurationManager.AppSettings["CareMail"]} for any inquiries or corrections regarding your salary.";
            }

            if (systemOwnerService.GetCurrentSystemOwner() == SystemOwner.Goldwings)
            {
                body += $"\n\n" +
                $"Please acknowledge receipt of your payslip by replying to this email.";
            }

            body += $"\n\n" +
            $"Thank you," +
            $"\n" +
            $"HRD";

            var attachments = new string[] { pdfFile };

            WriteToFile($"{paystubEmailLog} Sending...");

            SendWithCc(emailAddress, _emailConfig.PayslipCcEmails, subject, body, attachments, paystubEmailLog);

            await FinishAfterSentAsync(dataService, paystubEmail.RowID, fileName, emailAddress);
        }

        private string GetErrorMessage(
            string errorTitle,
            PayPeriod currentPayPeriod,
            int? employeeId,
            int? organizationId)
        {
            string errorMessage = string.Empty;

            if (currentPayPeriod == null)
            {
                errorMessage = $"{errorTitle} currentPayPeriod is null.";
            }
            if (employeeId == null)
            {
                errorMessage = $"{errorTitle} employeeId is null.";
            }
            if (organizationId == null)
            {
                errorMessage = $"{errorTitle} organizationId is null.";
            }

            return errorMessage;
        }

        private void WriteToFile(string Message)
        {
            string path = GetOrCreateDirectory(LogsFolderName);

            string fileName = $"ServiceLog_{DateTime.Now.Date.ToShortDateString().Replace('/', '_')}.txt";

            string filepath = Path.Combine(path, fileName);
            if (!System.IO.File.Exists(filepath))
            {
                // Create a file to write to.
                using (StreamWriter sw = System.IO.File.CreateText(filepath))
                {
                    sw.WriteLine($"[{DateTime.Now}] {Message}");
                }
            }
            else
            {
                using (StreamWriter sw = System.IO.File.AppendText(filepath))
                {
                    sw.WriteLine($"[{DateTime.Now}] {Message}");
                }
            }
        }

        private string GetOrCreateDirectory(string folderName)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, folderName);
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }

            return path;
        }
    }
}
