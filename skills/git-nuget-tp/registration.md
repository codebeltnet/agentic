# Registration and protection

Use [NuGet guidance](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) and [Trusted Publishing](https://www.nuget.org/account/trustedpublishing). No supported public policy management or validation API/CLI was identified. The token exchange is not a management interface. Check current documentation before changing this approach. Never scrape account pages or use private endpoints.

With authorized read access inspect GitHub Settings → Environments and the following resources with gh api (GET, paginate lists). Use the canonical repository and URL-encode environment names.

- repos/OWNER/REPO/environments/NAME including protection_rules, prevent_self_review, can_admins_bypass and deployment_branch_policy. Also inspect deployment-branch-policies for custom branch/tag patterns and custom protection integrations.
- Check environment and repository Actions secrets and variables with gh secret list and gh variable list using --repo, --env where applicable and --json name only. Check allowed organization settings and precedence. Presence alone cannot verify the profile.
- Link directly to https://github.com/OWNER/REPO/settings/environments with actual values. Preserve existing dedicated names. Defaults for new publication boundaries are NuGet.org, Docker Hub and GitHub Packages. Reserve Development, Staging and Production for deployments. Split shared jobs by destination without removing shared environments.

For generic environments stage a parallel replacement. With explicit configuration approval use the GitHub environments API to PUT the reviewed full protections on a new destination, including required reviewer IDs, wait timer, bypass and self-review settings and restricted deployment policy. Never issue an empty PUT. If the required protection cannot be established safely stop before binding a workflow. Recreate exact permitted refs and custom rules, verify by GET, and compare effective access before enabling use. Never weaken or blindly overwrite existing settings. Configure the confirmed profile with gh variable set at environment scope when authorized, or have the owner supply the secret securely. Preserve the existing compatible key convention. Never copy a publication key into the new trust route.

Sign in as the publishing user. Choose Trusted Publishing and add or inspect a policy. Render this table with values substituted per workflow and Package Owner. Mark unknown cells with the exact missing fact. Separate GitHub settings from policy fields.

| Field | Enter |
|---|---|
| CI/CD Provider | GitHub Actions |
| Policy Name | Distinct readable repository, workflow and destination label |
| Package Owner | Confirmed NuGet individual or organization controlling these IDs |
| Repository Owner | Current GitHub owner |
| Repository | Repository name only |
| Workflow File | Effective filename including extension, without directory |
| Environment | Exact reviewed GitHub job environment |
| Scopes | Push only new versions of existing packages unless new IDs are required |
| Glob Patterns and Packages | Exact evaluated IDs, one per line. Supply a copyable multiline block |
| NuGet/login user | Personal NuGet profile creating the policy, with active owner membership |
| GitHub setting | Effective environment variable or secret reference, default vars.NUGET_USER |

Use separate non-overlapping scopes for distinct owners. For a first package confirm eligibility and new-package rights, enable new packages and versions only for intended IDs and narrow afterward. Never infer wildcard rights. If no eligible Package Owner is offered, resolve onboarding with the owner before proceeding.

For moves, renames or protection changes compare original and target tuples including repository IDs. Stage matching policy and profile before switching by reviewed PR. Keep the prior protected path available for deliberate rollback, never automatic fallback. Check warnings for lost membership or locked owners. A temporarily active policy needs a successful authorized publication within seven days. Restart the window from the UI if expired. Verify activation, package contents and symbols before requesting cleanup.
