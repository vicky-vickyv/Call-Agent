using Microsoft.Extensions.Hosting;

namespace IVRAgent.Voice.Reports;

// Sends the queued reports and the queued mails to the support team. Does nothing until mail is set up (appsettings "Mail").
public sealed class ReportMailWorker(ReportMail mail, Issues.IssueDesk issues, ILogger<ReportMailWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var (started, issuesStarted) = (false, false);
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = TimeSpan.FromSeconds(10);
            try
            {
                if (mail.AnyReady)
                {
                    if (!started)
                        started = (await mail.CloseInterruptedAsync(stoppingToken)).Ok;
                    await mail.SendPendingAsync(stoppingToken);
                }
                if (issues.AnyMail)
                {
                    if (!issuesStarted)
                        issuesStarted = (await issues.CloseInterruptedAsync(stoppingToken)).Ok;
                    await issues.SendPendingAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("MAIL the queue could not be read (are Sql/21-mail-outbox.sql and Sql/22-issue-report.sql run?): {Error}", ex.Message);
                wait = TimeSpan.FromMinutes(5);
            }
            try
            {
                await Task.Delay(wait, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
