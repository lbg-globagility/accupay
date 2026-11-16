using AccuPay.Core.Entities;
using AccuPay.Core.Interfaces;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace AccuPay.Infrastructure.Data
{
    public class PaystubEmailRepository : IPaystubEmailRepository
    {
        private readonly PayrollContext _context;

        public PaystubEmailRepository(PayrollContext context)
        {
            _context = context;
        }

        #region Save

        public async Task SetStatusToFailed(int paystubEmailId, string errorLogMessage)
        {
            // A previous save on this context (e.g. Finish) may have failed and left its changes
            // pending; drop them so they don't make this save fail too and leave the row stuck on PROCESSING.
            DiscardPendingChanges();

            var paystubEmail = await _context.PaystubEmails
                .FirstOrDefaultAsync(x => x.RowID == paystubEmailId);

            if (paystubEmail != null)
            {
                paystubEmail.SetStatusToFailed(errorLogMessage);
                await _context.SaveChangesAsync();
            }
        }

        public async Task SetStatusToProcessing(int paystubEmailId)
        {
            var paystubEmail = await _context.PaystubEmails
                .FirstOrDefaultAsync(x => x.RowID == paystubEmailId);

            if (paystubEmail != null)
            {
                paystubEmail.SetStatusToProcessing();
                await _context.SaveChangesAsync();
            }
        }

        public async Task Finish(int id, string fileName, string emailAddress)
        {
            var paystubEmail = await _context.PaystubEmails
                .FirstOrDefaultAsync(x => x.RowID == id);

            if (paystubEmail != null)
            {
                var paystubEmailHistory = new PaystubEmailHistory();
                paystubEmailHistory.PaystubID = paystubEmail.PaystubID;
                paystubEmailHistory.ReferenceNumber = fileName;
                paystubEmailHistory.SentDateTime = DateTime.Now;
                paystubEmailHistory.SentBy = paystubEmail.CreatedBy;
                paystubEmailHistory.EmailAddress = emailAddress;
                paystubEmailHistory.IsActual = paystubEmail.IsActual;
                paystubEmailHistory.Type = paystubEmail.Type;

                _context.PaystubEmailHistories.Add(paystubEmailHistory);
                _context.PaystubEmails.Remove(paystubEmail);
                await _context.SaveChangesAsync();
            }
        }

        // EF Core 2.2 has no ChangeTracker.Clear(), so reset each pending entry by hand.
        private void DiscardPendingChanges()
        {
            var entries = _context.ChangeTracker.Entries()
                .Where(e => e.State != EntityState.Unchanged && e.State != EntityState.Detached)
                .ToList();

            foreach (var entry in entries)
            {
                if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Detached;
                }
                else
                {
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                }
            }
        }

        public async Task CreateManyAsync(ICollection<PaystubEmail> paystubEmails)
        {
            _context.PaystubEmails.AddRange(paystubEmails);
            await _context.SaveChangesAsync();
        }

        public async Task DeleteByEmployeeAndPayPeriodAsync(int employeeId, int payPeriodId)
        {
            var emails = await _context.PaystubEmails
                .Where(x => x.Paystub.EmployeeID == employeeId)
                .Where(x => x.Paystub.PayPeriodID == payPeriodId)
                .ToListAsync();

            if (!emails.Any()) return;

            _context.PaystubEmails.RemoveRange(emails);
            await _context.SaveChangesAsync();
        }

        public async Task DeleteByPayPeriodAsync(int payPeriodId)
        {
            var emails = await _context.PaystubEmails
                .Where(x => x.Paystub.PayPeriodID == payPeriodId)
                .ToListAsync();

            if (!emails.Any()) return;

            _context.PaystubEmails.RemoveRange(emails);
            await _context.SaveChangesAsync();
        }

        public async Task ResetAllProcessingAsync()
        {
            var emails = await _context.PaystubEmails
                .Where(x => x.Status == PaystubEmail.StatusProcessing)
                .ToListAsync();

            if (!emails.Any()) return;

            emails.ForEach((paystubEmail) =>
            {
                paystubEmail.ResetStatus();
            });

            _context.PaystubEmails.RemoveRange(emails);
            await _context.SaveChangesAsync();
        }

        #endregion Save

        #region Queries

        public PaystubEmail FirstOnQueueWithPaystubDetails()
        {
            return _context.PaystubEmails
                .Where(x => x.Status == PaystubEmail.StatusWaiting)
                .Include(x => x.Paystub.PayPeriod)
                .Include(x => x.Paystub.Employee)
                .FirstOrDefault();
        }

        public async Task<ICollection<PaystubEmail>> GetByPaystubIdsAsync(int[] paystubIds)
        {
            return await _context.PaystubEmails
                .Where(x => paystubIds.Contains(x.PaystubID))
                .AsNoTracking()
                .ToListAsync();
        }

        public async Task<ICollection<PaystubEmail>> GetAllOnQueueAsync()
        {
            return await _context.PaystubEmails
                .Where(x => x.Status != PaystubEmail.StatusFailed)
                .Include(x => x.Paystub.Employee)
                .AsNoTracking()
                .ToListAsync();
        }

        #endregion Queries
    }
}
