from __future__ import annotations

from kentops_agents.contracts import GuardClass
from kentops_agents.skills.security_guard import (
    classify_command,
    validate_gitops_pr_change,
)


def test_classify_command_rules() -> None:
    assert classify_command("kubectl delete pod x")[0] == GuardClass.BLOCKED
    assert classify_command("kubectl get pods -A")[0] == GuardClass.BLOCKED
    assert classify_command("kubectl get pods -a")[0] == GuardClass.ALLOWED
    assert classify_command("kubectl get pods -n demo-city")[0] == GuardClass.ALLOWED
    assert (
        classify_command("kubectl rollout undo deployment/payment -n demo-city")[0]
        == GuardClass.NEEDS_APPROVAL
    )
    assert classify_command("DROP TABLE users")[0] == GuardClass.BLOCKED
    assert classify_command("foo bar")[0] == GuardClass.NEEDS_APPROVAL


def test_validate_gitops_pr_change_rules() -> None:
    guard_ok, _ = validate_gitops_pr_change(
        "infra/city-manifests/odeme/kustomization.yaml", "image_revert"
    )
    assert guard_ok == GuardClass.NEEDS_APPROVAL

    guard_app_code, _ = validate_gitops_pr_change(
        "apps/odeme/Program.cs", "config_change"
    )
    assert guard_app_code == GuardClass.BLOCKED

    guard_bad_file, _ = validate_gitops_pr_change(
        "infra/city-manifests/odeme/deployment.yaml", "image_revert"
    )
    assert guard_bad_file == GuardClass.BLOCKED
