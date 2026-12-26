# 支付系统 Demo（Payment）

参照「支付系统 = 交易核心 + 支付核心」架构设计的 .NET Minimal API 演示项目，覆盖支付链路的核心概念：**幂等、渠道插件化、准实时对账、自动补偿**。

![架构图](payment-architecture.svg)

**[payment-demo 支付系统架构（在线交互版）](https://fangqiank.github.io/payment-demo/architecture.html)** — 可点击节点跳转 GitHub 源码对应行，含补偿状态机说明。

> SVG 动画需在浏览器中直接打开文件查看（GitHub 静态渲染不含动画）。

## 技术栈

- .NET 11 Minimal API（零框架依赖，单项目）
- SQLite（Microsoft.Data.Sqlite，WAL 模式）
- 原生 JS 单文件 SPA（零构建，由 API 静态托管）

## 核心设计

| 概念 | 实现 |
|---|---|
| 幂等防重支付 | `Orders.BizNo` 主键唯一索引兜底，并发重复请求由数据库层拦截 |
| 支付形态抽象 | 充值 / 提现 / 转账 / 退款，统一走 `POST /pay` |
| 渠道插件式接入 | `IPaymentChannel`（预支付 / 确认 / 冲正 / 查单），Mock 微信 + 支付宝 |
| 准实时对账 | 后台 `ReconcileJob` 每 10s 对比本地订单与渠道账单，状态不一致自动标记 `PendingComp` |
| 自动补偿 | 原子抢占（`UPDATE ... WHERE Status='PendingComp'` 防多实例重复冲正）→ 渠道查单防重复退款 → 冲正 |
| 失败重试与告警 | 冲正失败回退待补偿隔轮重试；满 5 次 → `CompFailed` 终态 + 告警转人工 |
| 崩溃恢复 | 抢占时间戳 + 1 分钟超时回收卡在 `Compensating` 的单 |
| 人工重放 | `POST /compensate/{bizNo}` 将 `CompFailed` 单重置回待补偿 |

## 运行

```bash
dotnet run --urls http://127.0.0.1:5080
# 浏览器打开 http://127.0.0.1:5080 即是 SPA 控制台
```

## 主要接口

| 方法 | 路径 | 说明 |
|---|---|---|
| POST | `/pay` | 支付（充值/提现/转账），BizNo 幂等 |
| POST | `/refund/{bizNo}` | 退款 |
| GET | `/orders[/{bizNo}]` | 订单查询 |
| GET | `/ledger` | 资金流水 |
| GET | `/compensation` | 待补偿单列表 |
| POST | `/reconcile` | 手动对账（body 传渠道账单） |
| POST | `/compensate` | 手动触发一轮补偿 |
| POST | `/compensate/{bizNo}` | 人工重放 CompFailed 单 |

## 冒烟检查

```bash
bash check.sh   # 幂等 / 退款记账 / 自动补偿闭环
```

## 状态机

```
PendingComp → 抢占(Compensating) → 查单防重 → 冲正 → Compensated
                    ├─ 失败 <5次 → 回 PendingComp 重试
                    ├─ 失败 ≥5次 → CompFailed + 告警
                    └─ 进程崩溃 → 1分钟超时回收 → PendingComp
CompFailed --(POST /compensate/{bizNo} 人工重放)--> PendingComp
```

## 已知简化（生产化方向）

- SQLite 单机存储，多实例部署需换 PostgreSQL 等并加分布式锁
- 渠道为 Mock，真实渠道需处理签名、异步回调通知、对账文件下载
- 告警仅写日志，生产应接监控（Prometheus / 钉钉 / 飞书 webhook）
- 补偿冲正前查单为简化版，真实系统需处理渠道查单的中间态
