using Microsoft.Data.Sqlite;

namespace PaymentDemo;

/// <summary>
/// 支付核心：支付行为编排。
/// 流程 = 幂等检查 → 选渠道 → 预支付 → 回调确认 → 异常处理 → 记账（文章 02-支付核心）。
/// 幂等快路径查库；并发重复请求由 Orders.BizNo 唯一索引（主键）在数据库层兜底。
/// </summary>
public class PaymentCore
{
    private readonly Db _db;
    private readonly Dictionary<string, IPaymentChannel> _channels;
    private readonly ILogger<PaymentCore> _logger;
    private const int MaxCompAttempts = 5; // 超过即告警转人工

    public PaymentCore(Db db, IEnumerable<IPaymentChannel> channels, ILogger<PaymentCore> logger)
    {
        _db = db;
        _channels = channels.ToDictionary(c => c.Name);
        _logger = logger;
    }

    public async Task<PaymentOrder> PayAsync(PayRequest req)
    {
        // 幂等快路径：同一业务单号重复请求，直接返回已有单
        var exists = _db.GetOrder(req.BizNo);
        if (exists is not null)
            return exists;

        var order = new PaymentOrder
        {
            BizNo = req.BizNo, Type = req.Type, Amount = req.Amount, Channel = req.Channel,
            Status = PayStatus.Processing,
        };

        try
        {
            _db.InsertOrder(order);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) // SQLITE_CONSTRAINT
        {
            // 唯一索引兜底：并发重复请求插入被数据库拒绝，回查原单
            return _db.GetOrder(req.BizNo)
                ?? throw new InvalidOperationException($"订单 {req.BizNo} 插入冲突但回查不到");
        }

        // 外部支付调用异步化：先拿预支付凭证给前端唤起收银台
        var channel = _channels[req.Channel];
        (order.PrepayId, order.ChannelTradeNo) = await channel.PrepayAsync(order);

        // 模拟第三方异步回调 → 支付结果确认
        order.Status = await channel.ConfirmAsync(order) ? PayStatus.Success : PayStatus.Failed;

        _db.UpdateOrder(order);
        if (order.Status == PayStatus.Success)
            _db.InsertLedger(new LedgerEntry(order.BizNo, order.Type, order.Amount, DateTime.Now));
        return order;
    }

    /// <summary>退款形态：只有支付成功的单可退（demo 简化为全额退）</summary>
    // ponytail: 查-改-写无事务保护，并发退款可能重复记账；真实系统用 UPDATE ... WHERE Status='Success' 原子化
    public PaymentOrder Refund(string bizNo)
    {
        var order = _db.GetOrder(bizNo)
            ?? throw new KeyNotFoundException($"订单 {bizNo} 不存在");
        if (order.Status != PayStatus.Success)
            throw new InvalidOperationException($"订单 {bizNo} 状态={order.Status}，不可退款");

        order.Status = PayStatus.Refunded;
        _db.UpdateOrder(order);
        _db.InsertLedger(new LedgerEntry($"{bizNo}-refund", PayType.退款, -order.Amount, DateTime.Now));
        return order;
    }

    /// <summary>
    /// 对账：本地 Orders 表 vs 渠道账单，捞出单边账和状态不一致（文章 03-对账/准实时对账）。
    /// 状态不一致的单（本地 Failed 但渠道已扣款）自动标记 PendingComp 待补偿。
    /// </summary>
    public List<string> Reconcile(Dictionary<string, decimal> channelBill)
    {
        var findings = new List<string>();
        foreach (var o in _db.GetAllOrders())
        {
            var inBill = channelBill.TryGetValue(o.BizNo, out var amt) && amt == o.Amount;
            switch (o.Status)
            {
                case PayStatus.Failed when inBill:
                    o.Status = PayStatus.PendingComp;
                    _db.UpdateOrder(o);
                    findings.Add($"[状态不一致] {o.BizNo} 本地=Failed 渠道=已扣款 {amt} → 已标记待补偿");
                    break;
                case PayStatus.Success or PayStatus.Refunded when inBill:
                    findings.Add($"[对平] {o.BizNo} {o.Amount}");
                    break;
                case PayStatus.Success or PayStatus.Refunded:
                    findings.Add($"[本地单边] {o.BizNo} 本地={o.Status} 渠道无记录 → 挂账待查");
                    break;
                // Failed 且渠道无单 / Processing / Created：不参与对账
            }
        }

        foreach (var (bizNo, amt) in channelBill)
            if (_db.GetOrder(bizNo) is null)
                findings.Add($"[渠道单边] {bizNo} 渠道扣款 {amt}，本地无单 → 挂账");
        return findings;
    }

    /// <summary>
    /// 补偿执行（文章 03-幂等 & 异常补偿）：原子抢占 → 渠道查单防重复退款 → 冲正。
    /// 渠道已冲正（上次渠道成功但本地未落终态）→ 直接落终态补流水；
    /// 失败 → 回退 PendingComp 重试；超过 MaxCompAttempts 次 → CompFailed 终态 + 告警转人工。
    /// </summary>
    public async Task<List<string>> CompensatePending()
    {
        var findings = new List<string>();
        foreach (var o in _db.GetAllOrders(PayStatus.PendingComp))
        {
            if (!_db.ClaimForCompensation(o.BizNo))
            {
                findings.Add($"[抢占失败] {o.BizNo} 已被其他实例抢走，跳过");
                continue;
            }
            o.Status = PayStatus.Compensating;
            o.CompAttempts++;
            var channel = _channels[o.Channel];

            // 查单防重：渠道侧已退过钱，不再冲正，直接对齐本地状态 + 补记流水
            if (await channel.QueryAsync(o) == ChannelOrderStatus.Reversed)
            {
                o.Status = PayStatus.Compensated;
                _db.UpdateOrder(o);
                _db.InsertLedger(new LedgerEntry($"{o.BizNo}-comp", PayType.退款, -o.Amount, DateTime.Now));
                findings.Add($"[查单防重] {o.BizNo} 渠道侧已冲正，跳过重复退款，直接补偿完成");
                continue;
            }

            if (await channel.ReverseAsync(o, o.CompAttempts))
            {
                o.Status = PayStatus.Compensated;
                _db.UpdateOrder(o);
                _db.InsertLedger(new LedgerEntry($"{o.BizNo}-comp", PayType.退款, -o.Amount, DateTime.Now));
                findings.Add($"[补偿成功] {o.BizNo} 第{o.CompAttempts}次冲正成功，已记退款流水");
            }
            else if (o.CompAttempts >= MaxCompAttempts)
            {
                o.Status = PayStatus.CompFailed; // 终态：不再自动重试，转人工
                _db.UpdateOrder(o);
                _logger.LogError("【补偿超限告警】{BizNo} 冲正失败 {Attempts} 次，已停止自动重试，转人工处理",
                    o.BizNo, o.CompAttempts);
                findings.Add($"[补偿超限] {o.BizNo} 失败 {o.CompAttempts} 次 → CompFailed，已告警转人工");
            }
            else
            {
                o.Status = PayStatus.PendingComp; // 归还，下一轮重试
                _db.UpdateOrder(o);
                findings.Add($"[补偿失败] {o.BizNo} 第{o.CompAttempts}次冲正失败，保持待补偿");
            }
        }
        return findings;
    }
}
