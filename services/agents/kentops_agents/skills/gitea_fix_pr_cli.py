"""Command line entry for the Gitea fix PR skill (demo script, manual runs, smoke tests).

Reads GITEA_URL, GITEA_PUBLIC_URL and GITEA_BOT_TOKEN from the environment (see gitea_fix_pr.from_env).
Example (image revert, the S1 fix):
    python -m kentops_agents.skills.gitea_fix_pr_cli --incident-id 3f6b1d8e-5a1c-4c52-9a35-2d7f1e9a0b11 \
        --incident-number 42 --service odeme-api --team odeme --target-path stub-odeme/kustomization.yaml \
        --image kentops/stub-odeme --from-tag 1.4.2 --to-tag 1.4.1 --hypothesis "..." --confidence 0.82
Prints the PR result as one JSON line. The Suggestion agent calls the same client class in-process.
"""

from __future__ import annotations

import argparse
import json
import os
import sys

from kentops_agents.contracts import RootCauseResult
from kentops_agents.skills.gitea_fix_pr import (
    FixChange,
    GiteaFixPrClient,
    register_with_bff,
)


def main(argv: list[str] | None = None) -> int:
    p = argparse.ArgumentParser(description="Open a GitOps fix PR in Gitea with the kentops-bot token.")
    p.add_argument("--incident-id", required=True)
    p.add_argument("--incident-number", type=int, required=True)
    p.add_argument("--service", required=True)
    p.add_argument("--team", required=True)
    p.add_argument("--target-path", required=True)
    p.add_argument("--image")
    p.add_argument("--from-tag")
    p.add_argument("--to-tag")
    p.add_argument("--key")
    p.add_argument("--old-value")
    p.add_argument("--new-value")
    p.add_argument("--hypothesis", required=True)
    p.add_argument("--confidence", type=float, required=True)
    p.add_argument("--needs-review", action="store_true")
    p.add_argument("--bff-url", help="register the PR with the BFF (POST /internal/incidents/{id}/fix-prs)")
    args = p.parse_args(argv)

    kind = "image_revert" if args.image else "config_change"
    change = FixChange(
        kind=kind,
        service=args.service,
        target_path=args.target_path,
        team=args.team,
        image=args.image,
        from_tag=args.from_tag,
        to_tag=args.to_tag,
        key=args.key,
        old_value=args.old_value,
        new_value=args.new_value,
    )
    root_cause = RootCauseResult(
        incident_id=args.incident_id,
        affected_services=[args.service],
        hypothesis=args.hypothesis,
        confidence=args.confidence,
        needs_review=args.needs_review,
    )
    result = GiteaFixPrClient.from_env().open_fix_pr(root_cause, change, args.incident_number)
    if args.bff_url:
        register_with_bff(
            args.bff_url,
            os.environ.get("AGENT_NAME", "suggestion-agent"),
            os.environ.get("INTERNAL_TOKEN"),
            args.incident_id,
            result,
        )
    print(json.dumps(result.model_dump()))
    return 0


if __name__ == "__main__":
    sys.exit(main())
