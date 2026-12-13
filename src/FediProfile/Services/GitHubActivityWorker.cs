namespace FediProfile.Services;

/// <summary>Periodically imports enabled GitHub and public feeds and retries delivery.</summary>
public sealed class GitHubActivityWorker(
    IConfiguration configuration,
    LocalDbFactory factory,
    GitHubActivityService activityService,
    ILogger<GitHubActivityWorker> logger,
    string fallbackDomain) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            var domains = configuration.GetSection("Domains").Get<string[]>() ?? [fallbackDomain];
            foreach (var fullDomain in domains.GroupBy(d => d.Split(':')[0], StringComparer.OrdinalIgnoreCase).Select(group => group.Last()))
            {
                if (stoppingToken.IsCancellationRequested)
                    return;
                var domain = fullDomain.Split(':')[0];
                try
                {
                    var users = await factory.GetInstance(domain).GetAllUsersAsync();
                    foreach (var user in users)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        try
                        {
                            var db = factory.GetInstance(domain, user.Slug);
                            var actorId = $"{(domain.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? "http" : "https")}://{fullDomain}/{user.Slug}";
                            var links = await db.GetAutoBoostLinksAsync();
                            foreach (var link in links.Where(link => GitHubActivityService.IsFeed(link.Icon) ||
                                GitHubActivityService.TryGetUsername(link.Url, out _)))
                            {
                                try
                                {
                                    if (GitHubActivityService.IsFeed(link.Icon))
                                        await activityService.ImportFeedAsync(db, link, actorId, stoppingToken);
                                    else
                                        await activityService.ImportAsync(db, link, actorId, stoppingToken);
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                                {
                                    logger.LogWarning(ex, "Failed to import activity link {LinkId} for {Actor}", link.Id, actorId);
                                }
                            }
                            await activityService.DeliverAsync(db, actorId, stoppingToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                        {
                            logger.LogError(ex, "Failed to process GitHub activity for {Domain}/{User}", domain, user.Slug);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Failed to process GitHub activity for domain {Domain}", domain);
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
