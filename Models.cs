namespace PaymentDemo;

/// <summary>支付形态：支付核心把所有支付抽象为四种形态（文章 02-支付核心）</summary>
public enum PayType { 充值, 提现, 退款, 转账 }

public enum PayStatus { Created, Processing, Success, Failed, Refunded, PendingComp, Compensating, Compensated, CompFailed }

/// <summary>
/// 支付单。BizNo 是唯一业务标识码：平台统一上下文，全链路传递（文章 03-服务治理）。
/// </summary>
public class PaymentOrder
{
    public required string BizNo { get; init; }
    public PayType Type { get; init; }
    public decimal Amount { get; init; }
    public string Channel { get; set; } = "";
    public string PrepayId { get; set; } = "";
    public string ChannelTradeNo { get; set; } = "";
    public PayStatus Status { get; set; } = PayStatus.Created;
    /// <summary>补偿冲正已尝试次数（待补偿重试用）</summary>
    public int CompAttempts { get; set; }
}

/// <summary>资金核算流水（文章 02-资金核算）</summary>
public record LedgerEntry(string BizNo, PayType Type, decimal Amount, DateTime Time);

public record PayRequest(string BizNo, PayType Type, decimal Amount, string Channel);
