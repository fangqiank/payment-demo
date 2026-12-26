namespace PaymentDemo;

/// <summary>
/// 准实时对账后台任务（文章 03-准实时对账）：每 10 秒拉一次模拟渠道账单，
/// 与 Orders 表比对，状态不一致的单由 Reconcile 自动标记待补偿。
/// </summary>
public class ReconcileJob(Db db, PaymentCore core, ILogger<ReconcileJob> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("准实时对账任务启动，每 10s 一轮");
        var bills = new MockChannelBillSource(db);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                // 先回收上轮崩溃遗留的 Compensating 单，再对账、补偿
                var reclaimed = db.ReclaimStuckCompensating();
                if (reclaimed > 0)
                    logger.LogInformation("回收 {Count} 张超时 Compensating 单 → PendingComp", reclaimed);

                var findings = core.Reconcile(await bills.GetBillAsync());
                foreach (var f in findings)
                    logger.LogInformation("对账 {Finding}", f);

                // 对账标记完 → 执行补偿；失败的留在待补偿，下一轮重试
                foreach (var f in await core.CompensatePending())
                    logger.LogInformation("补偿 {Finding}", f);
            }
            catch (Exception ex)
            {
                // 单轮失败不退出，下轮继续
                logger.LogError(ex, "对账轮次失败");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
