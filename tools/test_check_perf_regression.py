"""Unit tests for tools/check_perf_regression.py."""

import json
from pathlib import Path
import tempfile
import unittest

import check_perf_regression as checker


class CheckPerfRegressionTests(unittest.TestCase):
    def _sample_baseline(self):
        return {
            "formatVersion": 1,
            "scenarios": {
                "core.json": {
                    "metrics": {
                        "BuildMilliseconds[0]": {"value": 500.0, "unit": "ms", "budget": 5000.0},
                        "BuildMilliseconds[max]": {"value": 600.0, "unit": "ms"},
                        "MemoryIncrease": {"value": 100 * 1024 * 1024, "unit": "bytes", "budget": 512 * 1024 * 1024},
                    }
                },
                "lsp.json": {
                    "metrics": {
                        "SubsequentDefinition.MedianMilliseconds": {"value": 1.0, "unit": "ms"},
                    }
                },
            },
        }

    def test_passes_within_ratio_and_noise_floor(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "core.json").write_text(json.dumps({
                "BuildMilliseconds": [650.0, 700.0],
                "MemoryIncrease": 120 * 1024 * 1024,
            }), encoding="utf-8")
            # 1.0 ms -> 10.0 ms is 10x ratio, but within 25 ms noise floor
            (root / "lsp.json").write_text(json.dumps({
                "SubsequentDefinition": {"MedianMilliseconds": 10.0},
            }), encoding="utf-8")
            report = checker.evaluate(self._sample_baseline(), root, require_all=True)
            self.assertTrue(report["passed"])
            self.assertEqual(report["checkedCount"], 4)
            self.assertEqual(report["regressionCount"], 0)

    def test_fails_on_baseline_regression(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "core.json").write_text(json.dumps({
                "BuildMilliseconds": [800.0, 850.0],
                "MemoryIncrease": 100 * 1024 * 1024,
            }), encoding="utf-8")
            report = checker.evaluate(self._sample_baseline(), root, max_ratio=1.5, min_time_delta_ms=25.0)
            self.assertFalse(report["passed"])
            self.assertEqual(report["regressionCount"], 1)
            self.assertEqual(report["regressions"][0]["metric"], "BuildMilliseconds[0]")
            self.assertEqual(report["regressions"][0]["reason"], "baseline-regression")

    def test_fails_on_budget_exceeded_even_within_ratio(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            baseline = {
                "formatVersion": 1,
                "scenarios": {
                    "core.json": {
                        "metrics": {
                            "BuildMilliseconds[0]": {"value": 4500.0, "unit": "ms", "budget": 5000.0},
                        }
                    }
                },
            }
            (root / "core.json").write_text(json.dumps({"BuildMilliseconds": [5100.0]}), encoding="utf-8")
            report = checker.evaluate(baseline, root, max_ratio=1.5)
            self.assertFalse(report["passed"])
            self.assertEqual(report["regressions"][0]["reason"], "budget-exceeded")

    def test_require_all_fails_when_scenario_missing(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "core.json").write_text(json.dumps({
                "BuildMilliseconds": [500.0, 600.0],
                "MemoryIncrease": 100 * 1024 * 1024,
            }), encoding="utf-8")
            partial = checker.evaluate(self._sample_baseline(), root, require_all=False)
            self.assertTrue(partial["passed"])
            strict = checker.evaluate(self._sample_baseline(), root, require_all=True)
            self.assertFalse(strict["passed"])
            self.assertEqual(strict["missingFiles"], ["lsp.json"])

    def test_invalid_arguments_and_missing_keys_raise(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "core.json").write_text(json.dumps({"Other": 1}), encoding="utf-8")
            with self.assertRaises(ValueError):
                checker.evaluate(self._sample_baseline(), root, max_ratio=1.0)
            with self.assertRaises(KeyError):
                checker.evaluate(self._sample_baseline(), root)


if __name__ == "__main__":
    unittest.main()
