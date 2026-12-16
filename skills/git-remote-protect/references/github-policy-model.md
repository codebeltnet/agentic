# GitHub Repository Protection Policy Model

This reference documents the GitHub REST API governance surfaces, safety invariants, and policy schema used by `git-remote-protect`.

## Reference cases: xUnit and Cuemon

The baseline governance model comes directly from the Codebelt CI/CD modernization across `codebeltnet/xunit` (compliant reference) and `codebeltnet/cuemon` (drift reference):

- **Default branch ruleset (`main`)**: targets `~DEFAULT_BRANCH`, enforces `deletion`, `non_fast_forward`, `required_linear_history`, and `pull_request` (with `dismiss_stale_reviews_on_push: true` and repository-compatible `allowed_merge_methods` such as `["squash", "rebase"]`). Unrelated existing rules on the ruleset (such as `required_signatures`) are preserved on update, and a policy rule listed without `parameters` keeps the existing rule's parameters. Lockout checks run against that merged rule, so a kept approval count still counts when the policy removes bypass actors.
- **Required status checks ruleset (`PR quality gate`)**: targets `~DEFAULT_BRANCH`, enforces `required_status_checks` with explicit trusted provider `integration_id: 15368` (GitHub Actions) and `bypass_actors: []`. Never leave `integration_id` unset (`null`), which would allow any third-party app or commit status to satisfy the gate.
- **Immutable releases.** Read [repository release immutability](https://docs.github.com/en/rest/repos/repos#check-if-immutable-releases-are-enabled-for-a-repository) through `GET /repos/{owner}/{repo}/immutable-releases`. The policy boolean `immutable_releases` defaults to true. Require both `enabled` and `enforced_by_owner`. A 403 or masked 404 cannot authorize a change. Use PUT to enable and DELETE only after separate weakening authorization. Verify by reading again. Recovery cannot reverse an immutable publication.
- **Floating aliases.** Exclude tags with release records from alias candidates. A workflow trigger such as `v*` alone proves no alias usage. Keep `v1.0.0`, `v1.0.1` and `v2.0.0-preview.1` protected even when `v1` and `v1.0` move. GitHub fnmatch stars can consume dots. List only literal observed exceptions. The alias ruleset restricts creation, updates and deletion to repository admins by default. Review automation identities explicitly and check inherited restrictions. Reassess after introducing a new alias through the authorized creation process. Restore immutable coverage before removing a guard.
- **Split release-tag rulesets (`refs/tags/v*`)**: a derived policy keeps the refs an existing tag ruleset already covers and adds every release tag pattern discovered in workflows that it does not cover yet.
  - `Immutable release tags`: enforces `update` and `deletion` with `bypass_actors: []` so even repository administrators cannot move or delete released tags.
  - `Release tag creation`: enforces `creation` with authorized creator bypass (for example, `RepositoryRole` `actor_id: 5` for Repository Admin, `bypass_mode: "always"`). Because GitHub applies `bypass_actors` to every rule in a ruleset, combining `creation` with `update` or `deletion` in one ruleset creates a tag-immutability bypass hazard and is blocked.
- **Deployment environments and trusted refs**:
  - Dedicated publication environments (such as `nuget-org` or `NuGet.org`) restrict deployments via `custom_branch_policies: true` to tag pattern `v*`, including when `prerelease.yml` exposes a tag-guarded `workflow_dispatch` trigger; redundant narrower tag patterns such as `v*-*` are omitted when `v*` already covers them.
  - Promotion/deployment environments (such as `codebelt-net`, or `Production` when referenced by `deploy.yml` on `release: [published]` and `workflow_dispatch` on `main`) restrict deployments via `custom_branch_policies: true` to both branch `main` and tag `v*`.
  - GitHub's `protected_branches: true` policy never matches tags; enabling it on an environment targeted by tag-push or published-release workflows causes incompatible-ref failures and is blocked.
  - Allowing a deployment ref that the existing restriction blocked is a weakening. This covers a widened pattern (`v1*` to `v*`), an added branch, and tag patterns added when switching from `protected_branches` to custom policies. Under `protected_branches`, a branch counts as already allowed when legacy protection covers the default branch or an active branch ruleset with rules and no exclusions includes it. A pattern counts as covered only when every ref it matches is matched by the existing pattern, where `*` never crosses `/` and `**` does.
  - A `push` trigger without a branch or tag filter, or with only `branches-ignore`/`tags-ignore`, deploys from refs that no pattern list represents. A derived policy leaves that environment's existing ref restriction, or its absence, unchanged. A policy that newly restricts it is blocked as `incompatible_deployment_ref`.
  - Unreferenced environments (including legacy environments such as `Production` once workflows move to destination-specific environments, as well as unrelated environments such as `copilot`) and pre-existing legacy branch protection are preserved untouched.
- **Administrator deployment bypass and sole-reviewer awareness**:
  - Codebelt convention preserves administrator deployment bypass (`can_admins_bypass: true`) as an explicit, auditable recovery mechanism. An existing `can_admins_bypass: false` setting is not silently treated as compliant merely because it is stricter; it is surfaced as a policy deviation (`admin_bypass_recovery_policy`), distinguished from security weakening, and requires [preview approval](../SKILL.md#authorization-and-safety-posture) in either mode.
  - In single-maintainer repositories, enabling `prevent_self_review: true` on a single-reviewer environment or requiring approving PR reviews (`required_approving_review_count >= 1`) with zero bypass actors causes an operational self-lockout and is blocked before planning. Preserving or restoring sole-reviewer self-approval (`prevent_self_review: false`) is distinguished from security weakening (`sole_reviewer_deadlock_remediation`) and still requires an approved preview, whereas relaxing `prevent_self_review` on a multi-reviewer environment remains a blocking security weakening unless `--allow-weaken` is explicitly authorized.
- **GitHub Actions workflow permissions**: least-privilege defaults (`default_workflow_permissions: "read"`, `can_approve_pull_request_reviews: false`) while preserving unrelated repository Actions settings.

## Policy JSON schema (`codebeltnet/git-remote-protect/policy/1`)

When `--policy-file` is omitted, `assess` and `plan` dynamically derive a repository-tailored policy from discovered workflows, rulesets, environments, and collaborators while preserving stricter existing settings. Supply `--policy-file` to evaluate or enforce an explicit policy:

```json
{
  "schema": "codebeltnet/git-remote-protect/policy/1",
  "branch_rulesets": [
    {
      "name": "main",
      "enforcement": "active",
      "include_refs": ["~DEFAULT_BRANCH"],
      "exclude_refs": [],
      "bypass_actors": [],
      "rules": [
        { "type": "deletion" },
        { "type": "non_fast_forward" },
        { "type": "required_linear_history" },
        {
          "type": "pull_request",
          "parameters": {
            "required_approving_review_count": 0,
            "dismiss_stale_reviews_on_push": true,
            "require_code_owner_review": false,
            "require_last_push_approval": false,
            "required_review_thread_resolution": false,
            "allowed_merge_methods": ["squash", "rebase"]
          }
        }
      ]
    },
    {
      "name": "PR quality gate",
      "enforcement": "active",
      "include_refs": ["~DEFAULT_BRANCH"],
      "exclude_refs": [],
      "bypass_actors": [],
      "rules": [
        {
          "type": "required_status_checks",
          "parameters": {
            "strict_required_status_checks_policy": false,
            "do_not_enforce_on_create": false,
            "required_status_checks": [
              { "context": "PR quality gate", "integration_id": 15368 }
            ]
          }
        }
      ]
    }
  ],
  "tag_rulesets": [
    {
      "name": "Immutable release tags",
      "enforcement": "active",
      "include_refs": ["refs/tags/v*"],
      "exclude_refs": [],
      "bypass_actors": [],
      "rules": [{ "type": "update" }, { "type": "deletion" }]
    },
    {
      "name": "Release tag creation",
      "enforcement": "active",
      "include_refs": ["refs/tags/v*"],
      "exclude_refs": [],
      "bypass_actors": [
        { "actor_id": 5, "actor_type": "RepositoryRole", "bypass_mode": "always" }
      ],
      "rules": [{ "type": "creation" }]
    }
  ],
  "environments": [
    {
      "name": "Production",
      "wait_timer": 0,
      "prevent_self_review": false,
      "can_admins_bypass": true,
      "reviewers": [{ "type": "User", "id": 8550919, "login": "gimlichael" }],
      "deployment_branch_policy": {
        "protected_branches": false,
        "custom_branch_policies": true
      },
      "custom_branch_policies": [
        { "name": "main", "type": "branch" },
        { "name": "v*", "type": "tag" }
      ]
    }
  ],
  "immutable_releases": true,
  "actions_workflow_permissions": {
    "default_workflow_permissions": "read",
    "can_approve_pull_request_reviews": false
  }
}
```

## GitHub REST endpoints used

- Read-only discovery: `GET repos/{owner}/{repo}/immutable-releases`, `GET repos/{owner}/{repo}/tags`, `GET repos/{owner}/{repo}/releases` for alias candidates, `GET user`, `GET repos/{owner}/{repo}`, `GET repos/{owner}/{repo}/collaborators`, `GET repos/{owner}/{repo}/rulesets?includes_parents=true`, `GET repos/{owner}/{repo}/rulesets/{id}`, `GET repos/{owner}/{repo}/rules/branches/{default_branch}`, `GET repos/{owner}/{repo}/branches/{default_branch}/protection`, `GET repos/{owner}/{repo}/environments`, `GET repos/{owner}/{repo}/environments/{name}/deployment-branch-policies`, `GET repos/{owner}/{repo}/actions/permissions`, `GET repos/{owner}/{repo}/actions/permissions/workflow`, and recent commit/PR `check-runs`.
- Approval-gated mutations: `PUT/DELETE repos/{owner}/{repo}/immutable-releases`, `POST repos/{owner}/{repo}/rulesets`, `PUT repos/{owner}/{repo}/rulesets/{id}`, `PUT repos/{owner}/{repo}/environments/{name}`, `POST/DELETE repos/{owner}/{repo}/environments/{name}/deployment-branch-policies`, and `PUT repos/{owner}/{repo}/actions/permissions/workflow`.
- Inherited Organization and Enterprise rulesets (`source_type` other than `Repository`) are never mutated through repository endpoints.
- An inherited ruleset covers a desired ruleset only when it is active and readable, includes every ref the desired patterns match (so `refs/heads/*` does not cover `refs/heads/**`), excludes nothing the desired ruleset protects, grants no bypass actor the desired ruleset withholds, and carries every desired rule with the same desired parameters. Otherwise the repository ruleset is planned.
- A repository ruleset whose details cannot be read makes the assessment `incomplete`, so no plan is built from it.
