"""Compare performance test result JSON files against a recorded baseline."""

import argparse
import json
from pathlib import Path
import sys


def resolve_metric(payload, path):
    """Resolve a dotted metric path supporting [0] and [max] list selectors."""
    current = payload
    for part in path.split("."):
        if "[" in part and part.endswith("]"):
            name, selector = part[:-1].split("[", 1)
            if not isinstance(current, dict) or name not in current:
                raise KeyError(f"Missing key '{name}' in path '{path}'")
            seq = current[name]
            if not isinstance(seq, list) or not seq:
                raise ValueError(f"Expected non-empty list at '{name}' in path '{path}'")
            if selector == "max":
                current = max(seq)
            else:
                current = seq[int(selector)]
        else:
            if not isinstance(current, dict) or part not in current:
                raise KeyError(f"Missing key '{part}' in path '{path}'")
            current = current[part]
    if not isinstance(current, (int, float)) or isinstance(current, bool):
        raise ValueError(f"Metric '{path}' is not numeric: {current!r}")
    return float(current)


def evaluate(baseline_data, results_dir, max_ratio=1.5, min_time_delta_ms=25.0,
             min_memory_delta_bytes=8 * 1024 * 1024, require_all=False):
    if max_ratio <= 1.0:
        raise ValueError("max_ratio must be > 1.0")
    if min_time_delta_ms < 0 or min_memory_delta_bytes < 0:
        raise ValueError("noise floor deltas must be >= 0")

    scenarios = baseline_data.get("scenarios")
    if not isinstance(scenarios, dict) or not scenarios:
        raise ValueError("Baseline JSON must contain a non-empty 'scenarios' object.")

    results_root = Path(results_dir)
    checked = []
    regressions = []
    missing_files = []

    for filename, spec in scenarios.items():
        candidate_path = results_root / filename
        if not candidate_path.is_file():
            missing_files.append(filename)
            continue
        payload = json.loads(candidate_path.read_text(encoding="utf-8-sig"))
        for metric_path, meta in spec.get("metrics", {}).items():
            base = float(meta["value"])
            unit = meta.get("unit", "")
            budget = meta.get("budget")
            actual = resolve_metric(payload, metric_path)
            delta = actual - base
            ratio = (actual / base) if base > 0 else (1.0 if actual == 0 else float("inf"))
            noise_floor = min_time_delta_ms if unit == "ms" else (
                min_memory_delta_bytes if unit == "bytes" else 0.0
            )
            limit = max(base * max_ratio, base + noise_floor)
            budget_exceeded = budget is not None and actual > float(budget)
            baseline_exceeded = actual > limit
            status = "FAIL" if (budget_exceeded or baseline_exceeded) else "PASS"
            entry = {
                "file": filename,
                "metric": metric_path,
                "unit": unit,
                "baseline": base,
                "actual": actual,
                "delta": delta,
                "ratio": ratio,
                "limit": limit,
                "budget": budget,
                "status": status,
                "reason": (
                    "budget-exceeded" if budget_exceeded else
                    ("baseline-regression" if baseline_exceeded else "ok")
                ),
            }
            checked.append(entry)
            if status == "FAIL":
                regressions.append(entry)

    passed = (not regressions) and (not missing_files if require_all else len(checked) > 0)
    return {
        "passed": passed,
        "checkedCount": len(checked),
        "regressionCount": len(regressions),
        "missingFiles": missing_files,
        "checks": checked,
        "regressions": regressions,
    }


def format_value(value, unit):
    if unit == "bytes":
        return f"{value / (1024 * 1024):.2f} MiB"
    if unit == "ms":
        return f"{value:.2f} ms"
    return f"{value:.2f}"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", type=Path, required=True, help="Path to recorded baseline JSON.")
    parser.add_argument("--results", type=Path, required=True, help="Directory containing candidate TestResults JSON files.")
    parser.add_argument("--max-ratio", type=float, default=1.5, help="Allowed ratio over baseline (default: 1.5 = +50%%).")
    parser.add_argument("--min-time-delta-ms", type=float, default=25.0, help="Noise floor in ms before flagging a time regression (default: 25.0).")
    parser.add_argument("--min-memory-delta-mib", type=float, default=8.0, help="Noise floor in MiB before flagging a memory/allocation regression (default: 8.0).")
    parser.add_argument("--require-all", action="store_true", help="Fail if any baseline scenario JSON is missing from --results.")
    parser.add_argument("--json-out", type=Path, help="Optional path to write full comparison JSON.")
    args = parser.parse_args(argv)

    baseline_data = json.loads(args.baseline.read_text(encoding="utf-8-sig"))
    report = evaluate(
        baseline_data,
        args.results,
        max_ratio=args.max_ratio,
        min_time_delta_ms=args.min_time_delta_ms,
        min_memory_delta_bytes=args.min_memory_delta_mib * 1024 * 1024,
        require_all=args.require_all,
    )

    if args.json_out:
        args.json_out.parent.mkdir(parents=True, exist_ok=True)
        args.json_out.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    for item in report["checks"]:
        marker = "OK  " if item["status"] == "PASS" else "FAIL"
        print(
            f"[{marker}] {item['file']} :: {item['metric']}: "
            f"{format_value(item['actual'], item['unit'])} "
            f"(baseline {format_value(item['baseline'], item['unit'])}, "
            f"ratio {item['ratio']:.2f}x, limit {format_value(item['limit'], item['unit'])})"
        )

    if report["missingFiles"]:
        print(f"Missing scenarios ({len(report['missingFiles'])}): {', '.join(report['missingFiles'])}", file=sys.stderr)

    if not report["passed"]:
        print(f"Performance regression check FAILED ({report['regressionCount']} regressions).", file=sys.stderr)
        return 1

    print(f"Performance regression check PASSED ({report['checkedCount']} metrics checked).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
