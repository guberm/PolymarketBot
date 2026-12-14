"""Trade execution — paper trading and live Polymarket CLOB orders."""

import inspect
import json
import logging
import os
import re
import time
from typing import Any, Optional
from uuid import uuid4

import requests

from config import BotConfig
from models import Signal, Trade, Position, Side, TradeAction, ExitSignal, TopupCandidate
from portfolio import Portfolio
from runtime_safety import OrderFill, OrderJournal, TradingBlockedError, parse_order_fill

log = logging.getLogger("bot.trader")


class PaperTrader:
    """Simulated execution — deducts from bankroll, tracks positions, no real orders."""

    def execute(self, signal: Signal, portfolio: Portfolio) -> Optional[Trade]:
        market = signal.market
        price = signal.execution_price
        size_usd = signal.position_size_usd
        shares = size_usd / price if price > 0 else 0.0
        token_id = market.token_id_yes if signal.side == Side.YES else market.token_id_no

        position = Position(
            condition_id=market.condition_id,
            question=market.question,
            side=signal.side,
            token_id=token_id,
            entry_price=price,
            size_usd=size_usd,
            shares=shares,
            current_price=price,
            unrealized_pnl=0.0,
            category=market.category,
            event_title=market.event_title,
            fair_estimate_at_entry=signal.estimate.fair_probability,
            liquidation_limit_price=signal.limit_price,
            quote_age_seconds=signal.quote_age_seconds,
        )
        portfolio.open_position(position)

        return Trade(
            trade_id=str(uuid4()),
            condition_id=market.condition_id,
            question=market.question,
            side=signal.side,
            action=TradeAction.BUY,
            price=price,
            size_usd=size_usd,
            shares=shares,
            timestamp=time.time(),
            is_paper=True,
            rationale=signal.estimate.reasoning_summary,
            edge_at_entry=signal.edge,
            kelly_at_entry=signal.kelly_fraction,
            quoted_vwap=signal.execution_price,
            fill_status="MATCHED",
        )

    def execute_sell(self, exit_signal: ExitSignal, portfolio: Portfolio) -> Optional[Trade]:
        pos = exit_signal.position
        if not pos.book_depth_complete or pos.liquidation_limit_price <= 0:
            log.warning(f"SKIP PAPER SELL (insufficient bid depth): {pos.question[:40]}")
            return None
        pnl = portfolio.close_position(pos.condition_id, exit_signal.current_price)

        return Trade(
            trade_id=str(uuid4()),
            condition_id=pos.condition_id,
            question=pos.question,
            side=pos.side,
            action=TradeAction.SELL,
            price=exit_signal.current_price,
            size_usd=pos.size_usd,
            shares=pos.shares,
            timestamp=time.time(),
            is_paper=True,
            rationale=f"Exit: {exit_signal.exit_reason}",
            exit_reason=exit_signal.exit_reason,
            quoted_vwap=exit_signal.current_price,
            fill_status="MATCHED",
        )

    def execute_topup_and_sell(self, candidate: TopupCandidate, portfolio: Portfolio) -> Optional[Trade]:
        pos = candidate.position
        price = candidate.sell_vwap

        # Step 1: simulate BUY 5 tokens
        buy_shares = candidate.tokens_to_buy
        buy_cost = candidate.topup_cost
        portfolio.add_to_position(pos.condition_id, buy_shares, buy_cost)
        pos.book_depth_complete = True
        pos.liquidation_limit_price = candidate.sell_limit_price

        # Step 2: simulate SELL all tokens
        exit_signal = ExitSignal(pos, candidate.exit_reason, price,
                                 pos.shares * (price - pos.entry_price),
                                 (price - pos.entry_price) / pos.entry_price if pos.entry_price > 0 else 0.0)
        return self.execute_sell(exit_signal, portfolio)


def _optional_builder_config(clob_client_cls: Any) -> Any:
    """Build opt-in py-clob-client-v2 BuilderConfig when POLY_BUILDER_CODE is set."""
    raw_code = os.getenv("POLY_BUILDER_CODE", "").strip()
    if not re.fullmatch(r"0x[0-9a-fA-F]{64}", raw_code) or raw_code.lower() == "0x" + "0" * 64:
        return None
    if "builder_config" not in inspect.signature(clob_client_cls.__init__).parameters:
        return None
    try:
        from py_clob_client_v2.clob_types import BuilderConfig
    except ImportError:
        return None
    return BuilderConfig(builder_code=raw_code.lower())


class LiveTrader:
    """Real execution via the Polymarket CLOB V2 API."""

    def __init__(self, config: BotConfig):
        try:
            from py_clob_client_v2 import ApiCreds, ClobClient
        except ImportError:
            raise RuntimeError(
                "Live trading requires py-clob-client-v2>=1.1.0: pip install py-clob-client-v2"
            )

        creds = None
        if config.polymarket_api_key and config.polymarket_api_secret:
            creds = ApiCreds(
                api_key=config.polymarket_api_key,
                api_secret=config.polymarket_api_secret,
                api_passphrase=config.polymarket_api_passphrase,
            )

        client_kwargs: dict[str, Any] = {
            "host": config.clob_host,
            "key": config.polymarket_private_key or None,
            "chain_id": config.polymarket_chain_id,
            "creds": creds,
            "signature_type": config.polymarket_signature_type,
            "funder": config.polymarket_funder_address or None,
        }
        builder_cfg = _optional_builder_config(ClobClient)
        if builder_cfg is not None:
            client_kwargs["builder_config"] = builder_cfg

        self.client = ClobClient(**client_kwargs)

        if creds is None:
            self.client.set_api_creds(self.client.create_or_derive_api_key())
        self.journal = OrderJournal(config.data_dir)
        self.has_uncertain_intents = False
        self._unknown_post_streak = 0
        self._transport_blocked_until = 0.0
        self._data_dir = config.data_dir
        self._load_breaker_state()
        log.info("Live CLOB client initialized")

    def has_pending_intent_for(self, condition_id: str) -> bool:
        return any(r.get("condition_id") == condition_id for r in self.journal.pending())

    @property
    def transport_degraded(self) -> bool:
        """True while the transport circuit breaker is open (repeated unknown order outcomes)."""
        return time.time() < getattr(self, "_transport_blocked_until", 0.0)

    def _uncertain_gate(self, action: str) -> bool:
        """Deterministic guardrail: no new orders while any live POST outcome is unknown."""
        if self.transport_degraded:
            log.error(
                f"{action} refused — transport circuit breaker open after "
                f"{getattr(self, '_unknown_post_streak', 0)} unknown order outcomes; recovery reconciles intents on restart"
            )
            return True
        if not self.has_uncertain_intents:
            return False
        log.error(f"{action} refused — an earlier live order returned an unknown outcome; resolve pending-orders.json first")
        return True

    def _breaker_state_path(self) -> str:
        return os.path.join(getattr(self, "_data_dir", ""), "transport-breaker.json")

    def _load_breaker_state(self) -> None:
        try:
            with open(self._breaker_state_path(), encoding="utf-8") as fh:
                self._transport_blocked_until = float(json.load(fh).get("blocked_until", 0.0))
        except (OSError, ValueError):
            pass

    def _save_breaker_state(self) -> None:
        # The breaker must survive restarts: the observed hammering pattern was one
        # failed SELL per run, because recovery clears the intent and the exit retries.
        data_dir = getattr(self, "_data_dir", None)
        if not data_dir:
            return
        try:
            path = self._breaker_state_path()
            if self._transport_blocked_until > time.time():
                with open(path, "w", encoding="utf-8") as fh:
                    json.dump({"blocked_until": self._transport_blocked_until}, fh)
            elif os.path.exists(path):
                os.remove(path)
        except OSError:
            pass

    def _note_unknown_outcome(self) -> None:
        self._unknown_post_streak = getattr(self, "_unknown_post_streak", 0) + 1
        if self._unknown_post_streak >= 2:
            # Circuit breaker: several order POSTs hanging ~60s in a row (flagged VPN
            # exit IP) each burn a cycle and an intent; pause live orders for 15 min.
            self._transport_blocked_until = time.time() + 900
            self._save_breaker_state()
            log.error(
                "Transport circuit breaker OPEN for 15 min after "
                f"{self._unknown_post_streak} consecutive unknown order outcomes; live orders paused"
            )

    def _handle_order_post_failure(self, intent_id: str, exc: Exception, action: str) -> None:
        status = getattr(exc, "status_code", None)
        if isinstance(status, int) and 400 <= status < 500:
            self.journal.complete(intent_id)
            if status == 403:
                raise TradingBlockedError(f"CLOB rejected {action} with HTTP 403: {exc}") from exc
            log.error(f"CLOB rejected {action} with HTTP {status}: {exc}")
            return
        self.has_uncertain_intents = True
        self._note_unknown_outcome()
        log.error(f"CLOB {action} outcome unknown; intent retained for recovery: {exc}")
        if isinstance(exc, requests.exceptions.RequestException):
            log.warning(
                "Transport hint: order POSTs dying after ~60s with Gamma 406s afterwards usually mean "
                "this exit IP is flagged by Polymarket risk systems. Use a different VPN location or "
                "or run the bot through a bridge proxy in an allowed region (Dashboard ⚙ NETWORK → proxy fields); recovery sweeps any resting order on next start."
            )

    def _note_order_submitted(self) -> None:
        self._unknown_post_streak = 0
        self._transport_blocked_until = 0.0
        self._save_breaker_state()

    def confirm_applied_orders(self, portfolio: Portfolio) -> None:
        for record in self.journal.pending():
            if portfolio.has_applied_order(record.get("order_id", "")):
                self.journal.complete(record["intent_id"])

    def _cancel_resting_orders(self, token_id: str) -> None:
        """Cancel any resting CLOB order for this token left by a lost-response POST.

        The response of a POST /order can be lost after the server accepted it, so
        a GTC order may be resting without the bot knowing its id. Recovery sweeps
        the token's open orders and cancels them before reconciling on-chain state.
        """
        from py_clob_client_v2.client import OpenOrderParams
        orders = self.client.get_open_orders(OpenOrderParams(asset_id=token_id), only_first_page=True)
        ids = [o.get("id") for o in orders if isinstance(o, dict) and o.get("id")]
        if not ids:
            log.info(f"Open orders for {token_id[:12]}: 0")
            return
        log.warning(f"Cancelling {len(ids)} resting order(s) left by a lost-response intent")
        self.client.cancel_orders(ids)

    def recover_pending_orders(self, portfolio: Portfolio) -> bool:
        """Cancel/reconcile durable intents and apply fills exactly once before live trading resumes."""
        from persistence import append_trade, save_snapshot
        data_dir = portfolio.config.data_dir

        for record in self.journal.pending():
            intent_id = record["intent_id"]
            order_id = record.get("order_id", "")
            if order_id and portfolio.has_applied_order(order_id):
                self.journal.complete(intent_id)
                continue
            # Tokens already gone on-chain while the intent never produced an applied
            # order in the portfolio → the position closed externally (manual sell on
            # the website, or a lost-response fill). Closing the intent is safe: the
            # bankroll is corrected by the on-chain sync and no loss must be written.
            on_chain_probe = self._get_actual_conditional_balance(record.get("token_id", ""))
            if on_chain_probe is not None and on_chain_probe < 0.1 and not portfolio.has_position(record["condition_id"]):
                log.warning(
                    f"Pending {record.get('kind')} order {order_id}: tokens for {record.get('token_id', '')} are gone "
                    "on-chain and no tracked position remains; closing intent as external close"
                )
                self.journal.complete(intent_id)
                if "SELL" in record.get("kind", ""):
                    # A vanished SELL position is a real external close; a vanished BUY
                    # simply means the order never filled and needs no trade record.
                    from models import Trade as _TradeModel, TradeAction as _TradeAction, Side as _SideModel
                    append_trade(_TradeModel(
                        trade_id=str(uuid4()),
                        condition_id=record["condition_id"],
                        question=record.get("question", "Recovered order"),
                        side=_SideModel(record.get("side", "YES")),
                        action=_TradeAction.SELL,
                        price=0.0,
                        size_usd=0.0,
                        shares=0.0,
                        timestamp=time.time(),
                        is_paper=False,
                        rationale="External close detected during recovery: tokens gone on-chain, no tracked position",
                        exit_reason="external_close",
                    ), data_dir)
                    save_snapshot(portfolio.snapshot(), data_dir)
                continue
            if not order_id:
                # The POST response was lost: the order may still be resting on the
                # CLOB even though we never saw its id. Cancel any resting order for
                # this token first, then reconcile against the on-chain balance.
                sweep_ok = True
                try:
                    self._cancel_resting_orders(record.get("token_id", ""))
                except Exception as exc:
                    sweep_ok = False
                    log.warning(
                        f"Could not enumerate/cancel resting orders for "
                        f"{record.get('token_id', '')[:16]}: {exc}"
                    )

                on_chain = on_chain_probe
                if on_chain is not None and on_chain < 0.1:
                    log.warning(
                        f"Uncertain live order intent {intent_id}: tokens for "
                        f"{record.get('token_id', '')} are gone on-chain; "
                        "closing intent and removing tracked position without writing a loss"
                    )
                    self.journal.complete(intent_id)
                    vanished = next(
                        (p for p in portfolio.positions if p.token_id == record.get("token_id", "")), None
                    )
                    if vanished is not None:
                        portfolio.close_external_position(vanished.condition_id)
                    continue
                if not sweep_ok:
                    log.critical(
                        f"Uncertain live order intent {intent_id}: POST outcome unknown, token "
                        f"{record.get('token_id', '')} still on-chain "
                        f"({on_chain if on_chain is not None else 'unknown'}), and the resting-order "
                        "check failed — refusing live trading. Check Open Orders on polymarket.com "
                        "for this market, cancel any open order, then remove the intent from "
                        "pending-orders.json"
                    )
                    return False
                # Sweep succeeded: nothing is resting server-side anymore. Tokens still
                # held mean the order never (fully) filled — a fill would have moved them.
                remaining = on_chain if on_chain is not None else 0.0
                if ("SELL" in record.get("kind", "")
                        and 0.1 < remaining < record.get("requested", 0) - 0.1):
                    filled = record.get("requested", 0) - remaining
                    log.warning(
                        f"Lost-response SELL intent {intent_id} partially filled for "
                        f"{filled:.4f} shares; syncing tracked position"
                    )
                    portfolio.reduce_position(record["condition_id"], filled, record.get("limit_price", 0))
                    save_snapshot(portfolio.snapshot(), data_dir)
                log.warning(
                    f"Uncertain live order intent {intent_id}: no resting order and no fill "
                    f"(tokens={remaining:.4f}); closing intent and resuming"
                )
                self._note_unknown_outcome()
                self.journal.complete(intent_id)
                continue

            fill = None
            if record.get("fill_shares", 0) > 0:
                fill = OrderFill(
                    record.get("fill_status", "PARTIAL"), record["fill_shares"],
                    record.get("fill_value", 0), record.get("fill_price", record.get("limit_price", 0)),
                )
            else:
                try:
                    info = self.client.get_order(order_id)
                    if isinstance(info, dict):
                        fill = self._reconcile_order(
                            order_id, info, "BUY" if "BUY" in record.get("kind", "") else "SELL",
                            record.get("limit_price", 0), record.get("requested", 0), attempts=0,
                            delay_seconds=0,
                        )
                except Exception as exc:
                    log.error(f"Cannot reconcile pending order {order_id}: {exc}")
                    return False
                if fill is not None:
                    self.journal.filled(intent_id, fill)

            if fill is None:
                self.journal.complete(intent_id)
                continue
            trade = self._apply_recovered_order(record, fill, portfolio)
            if trade is None:
                return False
            save_snapshot(portfolio.snapshot(), portfolio.config.data_dir)
            append_trade(trade, portfolio.config.data_dir)
            self.journal.complete(intent_id)
            log.warning(f"Recovered pending {record.get('kind')} order {order_id} ({fill.shares:.4f} shares)")
        return True

    def _apply_recovered_order(self, record: dict, fill: OrderFill, portfolio: Portfolio) -> Optional[Trade]:
        order_id = record["order_id"]
        kind = record.get("kind", "")
        side = Side(record.get("side", "YES"))
        if kind == "BUY":
            if portfolio.has_position(record["condition_id"]):
                log.critical(f"Pending BUY {order_id} conflicts with an existing position")
                return None
            portfolio.open_position(Position(
                condition_id=record["condition_id"], question=record.get("question", "Recovered order"),
                side=side, token_id=record.get("token_id", ""), entry_price=fill.price,
                size_usd=fill.value, shares=fill.shares, current_price=fill.price, unrealized_pnl=0,
                category=record.get("category", "other"), event_title=record.get("event_title", ""),
                order_id=order_id,
                fair_estimate_at_entry=record.get("fair_estimate", 0),
                liquidation_limit_price=record.get("limit_price", 0),
            ))
        elif kind == "TOPUP_BUY":
            if not portfolio.has_position(record["condition_id"]):
                log.critical(f"Pending TOPUP BUY {order_id} has no position to update")
                return None
            portfolio.add_to_position(record["condition_id"], fill.shares, fill.value)
        elif kind in ("SELL", "TOPUP_SELL"):
            if not portfolio.has_position(record["condition_id"]):
                log.critical(f"Pending SELL {order_id} has no position to reduce")
                return None
            portfolio.reduce_position(record["condition_id"], fill.shares, fill.price)
        else:
            log.critical(f"Unknown pending order kind: {kind}")
            return None

        portfolio.mark_order_applied(order_id)
        return Trade(
            trade_id=str(uuid4()), condition_id=record["condition_id"],
            question=record.get("question", "Recovered order"), side=side,
            action=TradeAction.BUY if "BUY" in kind else TradeAction.SELL,
            price=fill.price, size_usd=fill.value, shares=fill.shares, timestamp=time.time(),
            order_id=order_id, is_paper=False, rationale=f"Recovered after restart: {kind}",
            exit_reason=record.get("exit_reason", ""), quoted_vwap=record.get("quoted_vwap", 0),
            fill_status=fill.status,
        )

    def get_balance(self) -> Optional[float]:
        """Fetch actual USDC balance from CLOB API. Returns balance in USD."""
        try:
            from py_clob_client_v2 import AssetType, BalanceAllowanceParams
            params = BalanceAllowanceParams(asset_type=AssetType.COLLATERAL)
            resp = self.client.get_balance_allowance(params)
            balance_raw = float(resp.get("balance", 0))
            # py-clob-client returns balance in atomic USDC units (6 decimals)
            return balance_raw / 1_000_000.0
        except Exception as e:
            log.warning(f"Balance check failed: {e}")
            return None

    def _reconcile_order(
        self, order_id: str, initial: dict, side: str, limit_price: float,
        requested: float, attempts: int = 5, delay_seconds: int = 3,
    ) -> Optional[OrderFill]:
        best = parse_order_fill(initial, side, limit_price)
        matched = best.status == "MATCHED"
        if matched and best.shares <= 0 and limit_price > 0:
            best = (OrderFill("MATCHED", requested / limit_price, requested, limit_price)
                    if side == "BUY" else OrderFill("MATCHED", requested, requested * limit_price, limit_price))
        for attempt in range(0 if matched else attempts):
            time.sleep(delay_seconds)
            try:
                info = self.client.get_order(order_id)
                if not isinstance(info, dict):
                    continue
                fill = parse_order_fill(info, side, limit_price)
                if fill.shares >= best.shares:
                    best = fill
                log.info(f"{side} order poll {attempt + 1}: status={fill.status}, filled={fill.shares:.4f}")
                if fill.status == "MATCHED":
                    matched = True
                    break
                if fill.status in ("CANCELLED", "DELAYED"):
                    break
            except Exception as exc:
                log.warning(f"Order status check failed: {exc}")
                break

        if not matched:
            try:
                from py_clob_client_v2 import OrderPayload
                self.client.cancel_order(OrderPayload(orderID=order_id))
            except Exception as exc:
                log.warning(f"Cancel failed: {exc}")
            try:
                final = self.client.get_order(order_id)
                if isinstance(final, dict):
                    fill = parse_order_fill(final, side, limit_price)
                    if fill.shares >= best.shares:
                        best = fill
            except Exception as exc:
                log.warning(f"Final order reconciliation failed: {exc}")

        if best.shares <= 1e-9:
            return None
        if best.status != "MATCHED":
            best = OrderFill("PARTIAL", best.shares, best.value, best.price)
        return best

    def execute(self, signal: Signal, portfolio: Portfolio) -> Optional[Trade]:
        from py_clob_client_v2 import OrderArgs, OrderType, Side as ClobSide

        if self._uncertain_gate("BUY"):
            return None
        market = signal.market
        # The pre-trade order-book quote already selected the worst acceptable level.
        price = signal.limit_price or signal.execution_price
        size_usd = signal.position_size_usd
        token_id = market.token_id_yes if signal.side == Side.YES else market.token_id_no

        try:
            order_args = OrderArgs(
                token_id=token_id,
                price=price,
                size=size_usd / price,
                side=ClobSide.BUY,
            )
            signed_order = self.client.create_order(order_args)
        except Exception as e:
            log.error(f"CLOB order creation failed: {e}")
            return None

        intent_id = self.journal.begin({
            "kind": "BUY", "condition_id": market.condition_id, "question": market.question,
            "side": signal.side.value, "token_id": token_id, "requested": size_usd,
            "limit_price": price, "category": market.category, "event_title": market.event_title,
            "fair_estimate": signal.estimate.fair_probability, "edge": signal.edge,
            "kelly": signal.kelly_fraction, "quoted_vwap": signal.execution_price,
        })
        try:
            resp = self.client.post_order(signed_order, OrderType.GTC)

            order_id = resp.get("orderID") or resp.get("id") or str(uuid4())
            self.journal.submitted(intent_id, order_id)
            self._note_order_submitted()
            log.info(f"CLOB GTC order submitted: {order_id}")

        except Exception as e:
            self._handle_order_post_failure(intent_id, e, "BUY")
            return None

        fill = self._reconcile_order(order_id, resp, "BUY", price, size_usd)
        if fill is None:
            self.journal.complete(intent_id)
            return None
        self.journal.filled(intent_id, fill)

        actual_cost, actual_shares, actual_price = fill.value, fill.shares, fill.price
        log.info(f"Fill: requested ${size_usd:.2f}, actual ${actual_cost:.2f} ({actual_shares:.2f} shares @ {actual_price:.4f})")

        position = Position(
            condition_id=market.condition_id,
            question=market.question,
            side=signal.side,
            token_id=token_id,
            entry_price=actual_price,
            size_usd=actual_cost,
            shares=actual_shares,
            current_price=actual_price,
            unrealized_pnl=0.0,
            category=market.category,
            event_title=market.event_title,
            order_id=order_id,
            fair_estimate_at_entry=signal.estimate.fair_probability,
            liquidation_limit_price=signal.limit_price,
            quote_age_seconds=signal.quote_age_seconds,
        )
        portfolio.open_position(position)
        portfolio.mark_order_applied(order_id)

        return Trade(
            trade_id=str(uuid4()),
            condition_id=market.condition_id,
            question=market.question,
            side=signal.side,
            action=TradeAction.BUY,
            price=actual_price,
            size_usd=actual_cost,
            shares=actual_shares,
            timestamp=time.time(),
            order_id=order_id,
            is_paper=False,
            rationale=signal.estimate.reasoning_summary,
            edge_at_entry=signal.edge,
            kelly_at_entry=signal.kelly_fraction,
            quoted_vwap=signal.execution_price,
            slippage_bps=(actual_price - signal.execution_price) / signal.execution_price * 10_000 if signal.execution_price else 0.0,
            fill_status=fill.status,
        )

    def _get_actual_conditional_balance(self, token_id: str) -> Optional[float]:
        """Refresh CLOB cache and return actual on-chain conditional token balance."""
        from py_clob_client_v2 import AssetType, BalanceAllowanceParams
        try:
            # Refresh CLOB's cached view of on-chain state
            self.client.update_balance_allowance(
                BalanceAllowanceParams(asset_type=AssetType.CONDITIONAL, token_id=token_id, signature_type=-1)
            )
        except Exception as e:
            log.debug(f"Conditional allowance update: {e}")
        try:
            resp = self.client.get_balance_allowance(
                BalanceAllowanceParams(asset_type=AssetType.CONDITIONAL, token_id=token_id, signature_type=-1)
            )
            balance_raw = float(resp.get("balance", 0))
            balance = balance_raw / 1_000_000.0
            log.info(f"[COND-BALANCE] {token_id[:12]}: {balance:.2f} tokens on-chain")
            return balance
        except Exception as e:
            log.warning(f"Conditional balance check failed: {e}")
            return None

    def verify_positions(self, positions: list) -> list[str]:
        """Check tracked positions against actual CLOB token balances.
        Returns list of condition_ids with zero on-chain balance (ghost positions).
        A position is considered a ghost if on-chain balance < 0.1 tokens.
        """
        ghosts = []
        for pos in positions:
            balance = self._get_actual_conditional_balance(pos.token_id)
            if balance is not None and balance < 0.1:
                log.warning(
                    f"Ghost detected: {pos.question[:50]}... "
                    f"(tracked={pos.shares:.2f} tokens, on-chain={balance:.2f})"
                )
                ghosts.append(pos.condition_id)
        return ghosts

    def execute_sell(self, exit_signal: ExitSignal, portfolio: Portfolio) -> Optional[Trade]:
        from py_clob_client_v2 import OrderArgs, OrderType, Side as ClobSide

        if self._uncertain_gate("SELL"):
            return None
        pos = exit_signal.position
        if not pos.book_depth_complete or pos.liquidation_limit_price <= 0:
            log.warning(f"SKIP SELL (insufficient bid depth): {pos.question[:40]}")
            return None
        price = pos.liquidation_limit_price

        # Get actual on-chain balance — GTC BUY orders can partially fill.
        # Portfolio may record more shares than actually settled on-chain.
        sell_shares = pos.shares
        actual_balance = self._get_actual_conditional_balance(pos.token_id)
        if actual_balance is not None and actual_balance < sell_shares:
            log.warning(f"Partial-fill detected: portfolio={sell_shares:.2f} tokens, on-chain={actual_balance:.2f}; selling actual amount")
            sell_shares = actual_balance

        if price < 0.01:
            log.warning(f"SKIP SELL (price {price:.4f} too low for CLOB): {pos.question[:40]}")
            return None

        if sell_shares < 5.0:
            log.warning(f"SKIP SELL (below CLOB minimum 5 tokens): {pos.question[:40]} {sell_shares:.2f} shares")
            return None

        try:
            order_args = OrderArgs(
                token_id=pos.token_id,
                price=price,
                size=sell_shares,
                side=ClobSide.SELL,
            )
            signed_order = self.client.create_order(order_args)
        except Exception as e:
            log.error(f"CLOB SELL order creation failed: {e}")
            return None

        intent_id = self.journal.begin({
            "kind": "SELL", "condition_id": pos.condition_id, "question": pos.question,
            "side": pos.side.value, "token_id": pos.token_id, "requested": sell_shares,
            "limit_price": price, "category": pos.category,
            "quoted_vwap": exit_signal.current_price, "exit_reason": exit_signal.exit_reason,
        })
        try:
            resp = self.client.post_order(signed_order, OrderType.GTC)
            order_id = resp.get("orderID") or resp.get("id") or str(uuid4())
            self.journal.submitted(intent_id, order_id)
            self._note_order_submitted()
            log.info(f"CLOB SELL GTC order submitted: {order_id}")
        except Exception as e:
            self._handle_order_post_failure(intent_id, e, "SELL")
            return None

        fill = self._reconcile_order(order_id, resp, "SELL", price, sell_shares, attempts=3, delay_seconds=2)
        if fill is None:
            self.journal.complete(intent_id)
            return None
        self.journal.filled(intent_id, fill)

        pnl = portfolio.reduce_position(pos.condition_id, fill.shares, fill.price)
        portfolio.mark_order_applied(order_id)
        log.info(f"SOLD: {pos.question[:40]}... PnL=${pnl:+.2f} ({exit_signal.exit_reason})")

        return Trade(
            trade_id=str(uuid4()),
            condition_id=pos.condition_id,
            question=pos.question,
            side=pos.side,
            action=TradeAction.SELL,
            price=fill.price,
            size_usd=fill.value,
            shares=fill.shares,
            timestamp=time.time(),
            order_id=order_id,
            is_paper=False,
            rationale=f"Exit: {exit_signal.exit_reason}",
            exit_reason=exit_signal.exit_reason,
            quoted_vwap=exit_signal.current_price,
            slippage_bps=(exit_signal.current_price - fill.price) / exit_signal.current_price * 10_000 if exit_signal.current_price else 0.0,
            fill_status=fill.status,
        )

    def execute_topup_and_sell(self, candidate: TopupCandidate, portfolio: Portfolio) -> Optional[Trade]:
        """Buy 5 tokens to reach CLOB minimum, then sell all tokens to exit stuck position."""
        from py_clob_client_v2 import OrderArgs, OrderType, Side as ClobSide

        if self._uncertain_gate("TOPUP+SELL"):
            return None
        pos = candidate.position
        buy_price = candidate.buy_limit_price
        sell_price = candidate.sell_limit_price

        # Step 1: BUY 5 tokens to top up position
        buy_usd = candidate.topup_cost
        log.info(f"TOPUP BUY: {pos.question[:40]}... 5 tokens @ limit {buy_price:.4f} (${buy_usd:.2f})")

        try:
            buy_args = OrderArgs(
                token_id=pos.token_id,
                price=buy_price,
                size=candidate.tokens_to_buy,
                side=ClobSide.BUY,
            )
            signed_order = self.client.create_order(buy_args)
        except Exception as e:
            log.error(f"TOPUP BUY order creation failed: {e}")
            return None

        buy_intent_id = self.journal.begin({
            "kind": "TOPUP_BUY", "condition_id": pos.condition_id, "question": pos.question,
            "side": pos.side.value, "token_id": pos.token_id, "requested": buy_usd,
            "limit_price": buy_price, "category": pos.category, "quoted_vwap": candidate.buy_vwap,
        })
        try:
            resp = self.client.post_order(signed_order, OrderType.GTC)
            buy_order_id = resp.get("orderID") or resp.get("id") or str(uuid4())
            self.journal.submitted(buy_intent_id, buy_order_id)
            self._note_order_submitted()
            log.info(f"TOPUP BUY GTC order submitted: {buy_order_id}")
        except Exception as e:
            self._handle_order_post_failure(buy_intent_id, e, "TOPUP BUY")
            return None

        buy_fill = self._reconcile_order(buy_order_id, resp, "BUY", buy_price, buy_usd, attempts=3, delay_seconds=2)
        if buy_fill is None:
            self.journal.complete(buy_intent_id)
            return None
        self.journal.filled(buy_intent_id, buy_fill)

        # BUY filled — update position in portfolio
        portfolio.add_to_position(pos.condition_id, buy_fill.shares, buy_fill.value)
        portfolio.mark_order_applied(buy_order_id)

        # Step 2: SELL all tokens (now >= 5). Use actual on-chain balance to avoid
        # "not enough balance" if earlier BUY was also partially filled.
        actual_balance = self._get_actual_conditional_balance(pos.token_id)
        total_shares = pos.shares  # already updated by add_to_position
        if actual_balance is not None and actual_balance < total_shares:
            log.warning(f"Partial-fill detected in topup: portfolio={total_shares:.2f}, on-chain={actual_balance:.2f}; selling actual")
            total_shares = actual_balance
        if total_shares < 5.0:
            log.warning(f"TOPUP partial fill left only {total_shares:.2f} tokens; cannot SELL yet")
            return None
        log.info(f"TOPUP SELL: {total_shares:.2f} tokens @ limit {sell_price:.4f}")

        try:
            sell_args = OrderArgs(
                token_id=pos.token_id,
                price=sell_price,
                size=total_shares,
                side=ClobSide.SELL,
            )
            signed_order = self.client.create_order(sell_args)
        except Exception as e:
            log.error(f"TOPUP SELL order creation failed (position now has {total_shares:.2f} tokens): {e}")
            return None

        sell_intent_id = self.journal.begin({
            "kind": "TOPUP_SELL", "condition_id": pos.condition_id, "question": pos.question,
            "side": pos.side.value, "token_id": pos.token_id, "requested": total_shares,
            "limit_price": sell_price, "category": pos.category,
            "quoted_vwap": candidate.sell_vwap, "exit_reason": candidate.exit_reason,
        })
        try:
            resp = self.client.post_order(signed_order, OrderType.GTC)
            sell_order_id = resp.get("orderID") or resp.get("id") or str(uuid4())
            self.journal.submitted(sell_intent_id, sell_order_id)
            self._note_order_submitted()
            log.info(f"TOPUP SELL GTC order submitted: {sell_order_id}")
        except Exception as e:
            self._handle_order_post_failure(sell_intent_id, e, "TOPUP SELL")
            return None

        sell_fill = self._reconcile_order(sell_order_id, resp, "SELL", sell_price, total_shares, attempts=3, delay_seconds=2)
        if sell_fill is None:
            self.journal.complete(sell_intent_id)
            return None
        self.journal.filled(sell_intent_id, sell_fill)

        pnl = portfolio.reduce_position(pos.condition_id, sell_fill.shares, sell_fill.price)
        portfolio.mark_order_applied(sell_order_id)
        log.info(f"TOPUP+SELL complete: {pos.question[:40]}... PnL=${pnl:+.2f} ({candidate.exit_reason})")

        return Trade(
            trade_id=str(uuid4()),
            condition_id=pos.condition_id,
            question=pos.question,
            side=pos.side,
            action=TradeAction.SELL,
            price=sell_fill.price,
            size_usd=sell_fill.value,
            shares=sell_fill.shares,
            timestamp=time.time(),
            order_id=sell_order_id,
            is_paper=False,
            rationale=f"Topup+Exit: {candidate.exit_reason}",
            exit_reason=candidate.exit_reason,
            quoted_vwap=candidate.sell_vwap,
            slippage_bps=(candidate.sell_vwap - sell_fill.price) / candidate.sell_vwap * 10_000 if candidate.sell_vwap else 0.0,
            fill_status=sell_fill.status,
        )
