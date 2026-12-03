"""Verify that all GitHub Actions workflows run only on explicit triggers."""
from pathlib import Path
import re
import unittest

WORKFLOWS_DIR = Path(__file__).resolve().parent.parent / ".github" / "workflows"
EXPECTED_JOB_IF = "github.event_name == 'workflow_dispatch' || github.event.label.name == 'run-actions'"
EXPECTED_CONCURRENCY_SUFFIX = "-${{ github.event.label.name || github.event_name }}"


def _top_level_section(text: str, name: str) -> str:
    lines = text.splitlines()
    start = None
    for index, line in enumerate(lines):
        if line == f"{name}:":
            start = index + 1
            break
    if start is None:
        return ""
    body = []
    for line in lines[start:]:
        if line and not line.startswith(" ") and not line.startswith("#"):
            break
        body.append(line)
    return "\n".join(body)


def validate_workflow_text(text: str, filename: str = "workflow.yml") -> list[str]:
    """Return a list of contract violations for a GitHub Actions workflow file."""
    errors: list[str] = []
    on_section = _top_level_section(text, "on")
    if not on_section:
        return [f"{filename}: missing on: section"]

    if re.search(r"^  push:\s*$", on_section, re.MULTILINE):
        errors.append(f"{filename}: automatic push trigger is forbidden")
    if not re.search(r"^  workflow_dispatch:\s*$", on_section, re.MULTILINE):
        errors.append(f"{filename}: missing workflow_dispatch trigger")

    pr_match = re.search(r"^  pull_request:\s*$", on_section, re.MULTILINE)
    if not pr_match:
        errors.append(f"{filename}: missing pull_request trigger")
    else:
        pr_lines = []
        for line in on_section[pr_match.end():].splitlines():
            if not line:
                continue
            if re.match(r"^  \S", line):
                break
            pr_lines.append(line)
        pr_block = "\n".join(pr_lines)
        if not re.search(r"^    types:\s*\[labeled\]\s*$", pr_block, re.MULTILINE):
            errors.append(f"{filename}: pull_request must restrict types to [labeled]")
        if not re.search(r"^    branches:\s*\[main\]\s*$", pr_block, re.MULTILINE):
            errors.append(f"{filename}: pull_request must target [main]")

    concurrency_section = _top_level_section(text, "concurrency")
    if concurrency_section:
        group_match = re.search(r"^  group:\s*(.+?)\s*$", concurrency_section, re.MULTILINE)
        if not group_match or EXPECTED_CONCURRENCY_SUFFIX not in group_match.group(1):
            errors.append(f"{filename}: concurrency.group must include {EXPECTED_CONCURRENCY_SUFFIX}")

    jobs_section = _top_level_section(text, "jobs")
    if not jobs_section:
        errors.append(f"{filename}: missing jobs: section")
        return errors

    job_blocks: list[tuple[str, list[str]]] = []
    for line in jobs_section.splitlines():
        job_header = re.match(r"^  ([A-Za-z0-9_-]+):\s*$", line)
        if job_header:
            job_blocks.append((job_header.group(1), []))
        elif job_blocks:
            job_blocks[-1][1].append(line)

    if not job_blocks:
        errors.append(f"{filename}: no jobs defined")
    for job_name, block in job_blocks:
        if_lines = [m.group(1).strip() for line in block if (m := re.match(r"^    if:\s*(.+)$", line))]
        if if_lines != [EXPECTED_JOB_IF]:
            errors.append(f"{filename}: job '{job_name}' must set if: {EXPECTED_JOB_IF}")

    return errors


class WorkflowTriggerPolicyTests(unittest.TestCase):
    def test_all_repository_workflows_follow_explicit_trigger_policy(self):
        workflows = sorted(WORKFLOWS_DIR.glob("*.yml"))
        self.assertGreaterEqual(len(workflows), 1)
        for workflow in workflows:
            errors = validate_workflow_text(workflow.read_text(encoding="utf-8"), workflow.name)
            self.assertEqual(errors, [], f"Violations in {workflow.name}: {errors}")

    def test_rejects_push_trigger_missing_guard_and_unscoped_concurrency(self):
        invalid = """name: Bad
on:
  workflow_dispatch:
  push:
    branches: [main]
  pull_request:
    branches: [main]

concurrency:
  group: bad-${{ github.ref }}
  cancel-in-progress: true

jobs:
  build:
    runs-on: ubuntu-latest
"""
        errors = validate_workflow_text(invalid, "bad.yml")
        self.assertTrue(any("push trigger" in e for e in errors))
        self.assertTrue(any("types to [labeled]" in e for e in errors))
        self.assertTrue(any("concurrency.group" in e for e in errors))
        self.assertTrue(any("job 'build'" in e for e in errors))

    def test_validates_multi_job_boundary_when_second_job_lacks_guard(self):
        partial = f"""name: Multi
on:
  workflow_dispatch:
  pull_request:
    types: [labeled]
    branches: [main]

jobs:
  first:
    if: {EXPECTED_JOB_IF}
    runs-on: macos-15
  second:
    runs-on: windows-2025
"""
        errors = validate_workflow_text(partial, "multi.yml")
        self.assertEqual(len(errors), 1)
        self.assertIn("job 'second'", errors[0])

    def test_rejects_empty_workflow(self):
        errors = validate_workflow_text("", "empty.yml")
        self.assertEqual(errors, ["empty.yml: missing on: section"])


if __name__ == "__main__":
    unittest.main()
