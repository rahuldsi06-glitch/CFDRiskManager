# Prop Firm Risk Guard (cTrader cBot in C#)

A firm-agnostic, Tradovate-style risk management and circuit-breaker cBot built in **C# (`cAlgo.API`)** for **cTrader**. Designed to work across CFD prop firms like **FundingPips**, **FTMO**, **The5ers**, etc.

## Recommended Presets by Prop Firm

| Setting | FundingPips (2-Step Std) | FTMO (2-Step Std) | FTMO (1-Step) |
| :--- | :--- | :--- | :--- |
| **Reset UTC Offset** | `2` (Winter) / `3` (Summer) | `1` (Winter) / `2` (Summer) | `1` (Winter) / `2` (Summer) |
| **Daily Baseline Mode** | `MaxBalanceOrEquity` | `BalanceOnly` | `BalanceOnly` |
| **Daily Loss Limit (%)** | `4.0` (Firm: 5%) | `4.0` (Firm: 5%) | `2.3` (Firm: 3%) |
| **Max Drawdown (%)** | `8.5` (Firm: 10% static) | `8.5` (Firm: 10% static) | `8.5` (Firm: 10% trailing) |
| **Trailing Drawdown** | `false` | `false` | `true` |

> Tip: Always set your personal `Daily Loss Limit (%)` 15–20% tighter than the firm's hard limit to absorb spread widening and slippage.

---

## Features (Tradovate Parity)
1. **Daily Loss Limit & Session Lockout:** Auto-flattens all positions, cancels pending orders, and blocks new trades until the next `00:00` reset in the firm's timezone.
2. **Daily Profit Target Lockout (Optional):** Locks the account once a daily profit target is hit (helps protect green days and stay within consistency/best-day rules).
3. **Max Drawdown Guard:** Supports both static (`InitialBalance`) and trailing (`High-Water Mark`) drawdown floors.
4. **Trade Guardrails:** Enforces `MaxTotalLots`, `MaxOpenPositions`, and optional `EmergencyStopLossPips` auto-attachment.
5. **Rollover & Weekend Auto-Flatten (Optional):** Cleanly flattens before daily rollover or Friday market close.

---

## How to Install & Run in cTrader
1. Open **cTrader Desktop** (or **cTrader Web → Algo**).
2. Go to **Algo → New → cBot (C#)** and name it `PropFirmRiskGuard`.
3. Paste [`PropFirmRiskGuard.cs`](./PropFirmRiskGuard.cs) and click **Build** (`Ctrl+B`).
4. Attach one instance to any chart (it monitors the entire account across all symbols), set your firm's parameters from the table above, and click **Start** (or deploy to **cTrader Cloud**).
