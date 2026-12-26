using System.Text.Json.Serialization;
using PaymentDemo;

var builder = WebApplication.CreateBuilder(args);
// 中文枚举名（"充值"）的 JSON 序列化/反序列化支持
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
var dbPath = Path.Combine(builder.Environment.ContentRootPath, "payments.db");
var db = new Db(dbPath);

// 渠道网关：插件式注册，新渠道加一个类即可
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(sp => new PaymentCore(db,
    new IPaymentChannel[] { new MockWechatChannel(), new MockAlipayChannel() },
    sp.GetRequiredService<ILogger<PaymentCore>>()));
builder.Services.AddHostedService<ReconcileJob>(); // 准实时对账：每 10s 一轮

var app = builder.Build();
var core = app.Services.GetRequiredService<PaymentCore>();
app.UseDefaultFiles(); // SPA：wwwroot/index.html
app.UseStaticFiles();

// 充值/提现/转账 → 支付形态（幂等键 = BizNo，重复调用返回原单）
app.MapPost("/pay", async (PayRequest req) => await core.PayAsync(req));

// 退款形态
app.MapPost("/refund/{bizNo}", (string bizNo) =>
    Results.Ok(core.Refund(bizNo)));

app.MapGet("/orders/{bizNo}", (string bizNo) =>
    db.GetOrder(bizNo) is { } o ? Results.Ok(o) : Results.NotFound());

// 全部订单（SPA 列表用）
app.MapGet("/orders", (Db db) => db.GetAllOrders());

app.MapGet("/ledger", () => db.GetLedger());

// 对账：body 传渠道侧账单 {"BIZ-xxx": 金额}（也可等后台任务每 10s 自动跑）
app.MapPost("/reconcile", (Dictionary<string, decimal> channelBill) => core.Reconcile(channelBill));

// 待补偿单列表（含超限 CompFailed 单，前端标注转人工）
app.MapGet("/compensation", (Db db) =>
    db.GetAllOrders(PayStatus.PendingComp).Concat(db.GetAllOrders(PayStatus.CompFailed)));

// 手动触发一轮补偿（多实例幂等验证：并发调用只有一个实例抢到每张单）
app.MapPost("/compensate", async (PaymentCore core) => await core.CompensatePending());

// 人工重放：把 CompFailed 单重置回待补偿，等下一轮自动补偿；单不存在或非 CompFailed → 404
app.MapPost("/compensate/{bizNo}", (string bizNo, Db db) =>
    db.RequeueCompFailed(bizNo) ? Results.Ok(db.GetOrder(bizNo))
                                : Results.NotFound(new { message = $"单 {bizNo} 不存在或状态不是 CompFailed" }));

app.Run();
