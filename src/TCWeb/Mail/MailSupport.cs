using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

using TradeControl.Web.Data;
using TradeControl.Web.Models;

namespace TradeControl.Web.Mail
{
    public class MailSupport : MailService
    {
        string LogCode { get; }
        MailDocument Document { get; }
        NodeContext NodeContext { get; }
      
        public MailSupport(NodeContext nodeContext, MailDocument mailDocument, string logCode,
            IPlatformEmailSender platformEmailSender = null) : base(platformEmailSender)
        {
            NodeContext = nodeContext;
            LogCode = logCode;
            Document = mailDocument;
        }
        public async Task Send(string emailAddress)
        {
            await Send(emailAddress, string.Empty);
        }

        public async Task Send(string emailAddress, string note)
        {
            try
            {
                Document.Name = emailAddress;
                Document.EmailTo = emailAddress;
                Document.Subject = "support";

                await WriteCompanyDetails();

                if (string.IsNullOrWhiteSpace(LogCode))
                    throw new InvalidOperationException("An Event Viewer reference is required.");
                var log = await NodeContext.App_tbEventLogs.FirstAsync(l => l.LogCode == LogCode);
                WriteRequestDetails(log.LogCode, log.EventMessage, note);

                await SendDocument(Document);
            }
            catch (Exception e)
            {
                await NodeContext.ErrorLog(e);
                throw;
            }
        }

        public async Task SendRequest(string emailAddress, string requestReference,
            string message, string note)
        {
            try
            {
                Document.Name = emailAddress;
                Document.EmailTo = emailAddress;
                Document.Subject = $"support {requestReference}";

                await WriteCompanyDetails();
                WriteRequestDetails(requestReference, message, note);
                await SendDocument(Document);
            }
            catch (Exception e)
            {
                await NodeContext.ErrorLog(e);
                throw;
            }
        }

        private void WriteRequestDetails(string reference, string message, string note)
        {
            Document.Arguments.Add("LogCode", WebUtility.HtmlEncode(reference));
            Document.Arguments.Add("EventMessage", WebUtility.HtmlEncode(message));
            Document.Arguments.Add("Note", WebUtility.HtmlEncode(note));
        }

        private async Task WriteCompanyDetails()
        {
            var company = await NodeContext.Usr_Doc.Take(1).SingleOrDefaultAsync();

            Document.Arguments.Add("CompanyName", company.CompanyName);
            Document.Arguments.Add("CompanyAddress", company.CompanyAddress);
            Document.Arguments.Add("CompanyEmailAddress", company.CompanyEmailAddress);
            if (PlatformEmailOptions.IsValidEmailAddress(company.CompanyEmailAddress))
                Document.ReplyTo = company.CompanyEmailAddress;
            Document.Arguments.Add("CompanyWebsite", company.CompanyWebsite);
            Document.Arguments.Add("CompanyPhoneNumber", company.CompanyPhoneNumber);
            Document.Arguments.Add("CompanyNumber", company.CompanyNumber);
            Document.Arguments.Add("VatNumber", company.VatNumber);
        }

    }
}
