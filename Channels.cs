namespace PaymentDemo;

/// <summary>渠道侧查单结果（补偿前查询，防重复退款）</summary>
public enum ChannelOrderStatus { Paid, Reversed }

/// <summary>
/// 渠道网关：第三方支付工具的插件式抽象（文章 02-渠道网关 / 支付行为编排）。
/// 新增支付渠道 = 新增一个实现 + 注册，不改编排逻辑。
/// </summary>
public interface IPaymentChannel
{
    string Name { get; }
    /// <summary>获取预支付凭证（外部调用，天然异步）</summary>
    Task<(string PrepayId, string TradeNo)> PrepayAsync(PaymentOrder order);
    /// <summary>模拟第三方支付结果回调确认</summary>
    Task<bool> ConfirmAsync(PaymentOrder order);
    /// <summary>渠道冲正/退款接口（补偿执行用）；attempt 从 1 开始</summary>
    Task<bool> ReverseAsync(PaymentOrder order, int attempt);
    /// <summary>渠道查单：冲正前查询渠道侧是否已退款</summary>
    Task<ChannelOrderStatus> QueryAsync(PaymentOrder order);
}

public class MockWechatChannel : IPaymentChannel
{
    private readonly HashSet<string> _reversed = new(); // 模拟渠道侧冲正记录
    public string Name => "wechat";
    public Task<(string, string)> PrepayAsync(PaymentOrder o) =>
        Task.FromResult(($"wx_prepay_{o.BizNo}", $"wx_trade_{o.BizNo}"));
    public Task<bool> ConfirmAsync(PaymentOrder o) => Task.FromResult(true);
    public Task<bool> ReverseAsync(PaymentOrder o, int attempt) { _reversed.Add(o.BizNo); return Task.FromResult(true); }
    public Task<ChannelOrderStatus> QueryAsync(PaymentOrder o) =>
        Task.FromResult(_reversed.Contains(o.BizNo) ? ChannelOrderStatus.Reversed : ChannelOrderStatus.Paid);
}

public class MockAlipayChannel : IPaymentChannel
{
    private readonly HashSet<string> _reversed = new(); // 模拟渠道侧冲正记录
    public string Name => "alipay";
    public Task<(string, string)> PrepayAsync(PaymentOrder o) =>
        Task.FromResult(($"ali_prepay_{o.BizNo}", $"ali_trade_{o.BizNo}"));

    // 模拟渠道风控：大额走异步清结算，确认时先返回失败
    public Task<bool> ConfirmAsync(PaymentOrder o) => Task.FromResult(o.Amount <= 10000m);

    public Task<ChannelOrderStatus> QueryAsync(PaymentOrder o) =>
        // GHOST- 前缀：测试钩子，模拟"渠道已冲正但响应丢失"（上次补偿渠道侧成功、本地误判失败）
        _reversed.Contains(o.BizNo) || o.BizNo.StartsWith("GHOST-")
            ? Task.FromResult(ChannelOrderStatus.Reversed)
            : Task.FromResult(ChannelOrderStatus.Paid);

    public Task<bool> ReverseAsync(PaymentOrder o, int attempt)
    {
        if (o.BizNo.StartsWith("FAIL-")) return Task.FromResult(false); // 测试钩子：恒失败，演示超限告警
        if (attempt < 3) return Task.FromResult(false); // 前两次失败（渠道清结算中）
        _reversed.Add(o.BizNo);
        return Task.FromResult(true);
    }
}

/// <summary>
/// 模拟渠道侧账单：凡拿到渠道交易号的单，渠道账单里都是「已扣款」。
/// 与本地 Failed 状态天然形成不一致，供准实时对账演示（文章 03-准实时对账）。
/// </summary>
public class MockChannelBillSource(Db db)
{
    public Task<Dictionary<string, decimal>> GetBillAsync() =>
        Task.FromResult(db.GetAllOrders()
            .Where(o => o.ChannelTradeNo != "")
            .ToDictionary(o => o.BizNo, o => o.Amount));
}
