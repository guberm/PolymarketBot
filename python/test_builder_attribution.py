"""Unit tests for opt-in Polymarket V2 BuilderConfig attribution in LiveTrader."""

import os
import sys
import tempfile
import types
import unittest
from unittest.mock import patch

from config import BotConfig
import trader


def _install_stub_v2(
    calls: list[dict],
    support_builder_config: bool = True,
    with_builder_config_cls: bool = True,
) -> dict[str, object]:
    modules: dict[str, object] = {}

    v2_mod = types.ModuleType("py_clob_client_v2")

    class ApiCreds:
        def __init__(self, api_key: str, api_secret: str, api_passphrase: str):
            self.api_key = api_key
            self.api_secret = api_secret
            self.api_passphrase = api_passphrase

    if support_builder_config:
        class ClobClient:
            def __init__(
                self,
                host: str,
                key: str | None,
                chain_id: int,
                creds: object,
                signature_type: int,
                funder: str | None,
                builder_config: object = None,
            ):
                calls.append({
                    "host": host,
                    "chain_id": chain_id,
                    "creds": creds,
                    "builder_config": builder_config,
                })

            def set_api_creds(self, creds: object) -> None:
                pass

            def create_or_derive_api_key(self) -> dict[str, str]:
                return {"apiKey": "derived"}
    else:
        class ClobClient:
            def __init__(
                self,
                host: str,
                key: str | None,
                chain_id: int,
                creds: object,
                signature_type: int,
                funder: str | None,
            ):
                calls.append({
                    "host": host,
                    "chain_id": chain_id,
                    "creds": creds,
                })

            def set_api_creds(self, creds: object) -> None:
                pass

            def create_or_derive_api_key(self) -> dict[str, str]:
                return {"apiKey": "derived"}

    v2_mod.ApiCreds = ApiCreds  # type: ignore[attr-defined]
    v2_mod.ClobClient = ClobClient  # type: ignore[attr-defined]
    modules["py_clob_client_v2"] = v2_mod

    if with_builder_config_cls:
        clob_types_mod = types.ModuleType("py_clob_client_v2.clob_types")

        class BuilderConfig:
            def __init__(self, builder_code: str):
                self.builder_code = builder_code

        clob_types_mod.BuilderConfig = BuilderConfig  # type: ignore[attr-defined]
        modules["py_clob_client_v2.clob_types"] = clob_types_mod
    else:
        modules["py_clob_client_v2.clob_types"] = None

    return modules


class LiveTraderBuilderAttributionTests(unittest.TestCase):
    def _init_live_trader(
        self,
        env: dict[str, str],
        support_builder_config: bool = True,
        with_builder_config_cls: bool = True,
    ) -> list[dict]:
        calls: list[dict] = []
        modules = _install_stub_v2(
            calls,
            support_builder_config=support_builder_config,
            with_builder_config_cls=with_builder_config_cls,
        )
        with tempfile.TemporaryDirectory() as tmpdir:
            cfg = BotConfig(
                data_dir=tmpdir,
                polymarket_api_key="k",
                polymarket_api_secret="s",
                polymarket_api_passphrase="p",
                polymarket_private_key="0x" + "1" * 64,
            )
            with patch.dict(os.environ, env, clear=True), patch.dict(sys.modules, modules):
                trader.LiveTrader(cfg)
        return calls

    def test_disabled_by_default_omits_builder_config(self) -> None:
        calls = self._init_live_trader({})
        self.assertEqual(len(calls), 1)
        self.assertIsNone(calls[0]["builder_config"])

    def test_zero_or_malformed_builder_code_is_ignored(self) -> None:
        zero_code = "0x" + "0" * 64
        for bad in (zero_code, "not-hex", "0x1234"):
            calls = self._init_live_trader({"POLY_BUILDER_CODE": bad})
            self.assertIsNone(calls[0]["builder_config"])

    def test_valid_nonzero_builder_code_attaches_normalized_builder_config(self) -> None:
        sample_code = "0x" + "AB" * 32
        calls = self._init_live_trader({"POLY_BUILDER_CODE": f"  {sample_code}  "})
        cfg = calls[0].get("builder_config")
        self.assertIsNotNone(cfg)
        self.assertEqual(cfg.builder_code, sample_code.lower())

    def test_older_client_without_builder_param_still_initializes(self) -> None:
        sample_code = "0x" + "cd" * 32
        calls = self._init_live_trader(
            {"POLY_BUILDER_CODE": sample_code},
            support_builder_config=False,
        )
        self.assertNotIn("builder_config", calls[0])

    def test_missing_clob_types_degrades_gracefully(self) -> None:
        sample_code = "0x" + "ef" * 32
        calls = self._init_live_trader(
            {"POLY_BUILDER_CODE": sample_code},
            support_builder_config=True,
            with_builder_config_cls=False,
        )
        self.assertIsNone(calls[0]["builder_config"])


if __name__ == "__main__":
    unittest.main()
