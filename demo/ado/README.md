# Velo On-Call demo organization

A small Azure DevOps project that gives Velo On-Call something real to talk about: a stand-in shop
with a **Deploy Prod** pipeline that can be broken by a pull request, and a **Rollback Prod**
pipeline Velo can start on a spoken yes. Nothing here deploys anywhere.

Use a separate Azure DevOps organization for this. The judges' line lets anyone call, so it must
only ever point at demo data.

## What's in it

| Path | What it does |
|---|---|
| `app/config.json` | The shop's settings. `checkoutTimeoutSeconds` below 5 makes the deploy fail. |
| `app/smoke-test.sh` | Runs after "deploying" and fails the same way a real checkout would. |
| `pipelines/deploy-prod.yml` | **Deploy Prod**: runs on every merge to `main` and twice each weekday, so DORA history builds up. |
| `pipelines/rollback-prod.yml` | **Rollback Prod**: never runs on its own. Velo starts it after a spoken yes. |
| `setup-demo-org.sh` | Creates the project, pushes the files above and creates both pipelines. Safe to run again. |

Both pipeline names contain "Prod", so Velo counts both as deployments. A rollback that succeeds
after a failed deploy is what Velo measures as time to restore.

## Set it up

1. Create a new Azure DevOps organization for the demo.
2. Under **Organization settings > Billing**, link an Azure subscription. That turns on the free tier
   of Microsoft-hosted pipelines (one job at a time, 1,800 minutes a month); these pipelines use
   about 100 minutes a month. Without it, new organizations can't run hosted pipelines at all.
3. Create a PAT for the setup script only, with **Project and Team** (Read, write and manage),
   **Code** (Read and write) and **Build** (Read and execute). Then run:

   ```bash
   ADO_ORG=<org> ADO_PROJECT="Velo Demo" ADO_SETUP_PAT=<pat> ./demo/ado/setup-demo-org.sh
   ```

   It prints the `OrgId`, `ProjectId` and `RollbackPipelineId` for Velo's Voice config.
   Revoke this PAT afterwards.
4. Install the Velo extension in the demo organization, open Velo in the project and run a sync.
   That registers the build and pull request webhooks that start the on-call call.
5. Create the two runtime PATs from `HACKATHON.md` (`AdoWorkItemToken` and `AdoPipelineToken`),
   scoped to this organization only (global PATs stop working on January 27, 2027), with a custom
   expiry after judging ends on February 16. The default expiry is 30 days.
6. Let the schedule run for a couple of weeks before recording, so the metrics have history.

## Break it on purpose

For the demo video, open a pull request that changes `checkoutTimeoutSeconds` in `app/config.json`
to `2` (for example "Tighten checkout timeout to 2s") and complete it. **Deploy Prod** fails its smoke
test, Velo calls the on-call number, names that pull request, and offers to open an incident, start
**Rollback Prod** and call the author.

To show the author call, write that pull request from a second Azure DevOps user whose phone number
is in the line's `Contacts`. Afterwards, revert it with another pull request so the next scheduled
deploy goes green again.
