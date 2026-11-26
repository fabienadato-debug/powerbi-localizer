# Power BI Localizer

A local .NET 10 API that retrieves a Fabric workspace's PBIR/TMDL definitions,
translates interface text through an Azure OpenAI model hosted in Microsoft
Foundry, builds a persistent preview, and applies or restores definitions explicitly.
No MCP server or Power BI Desktop is needed by the service.

## Architecture

```mermaid
flowchart TB
    caller["Caller: PowerShell or HTTP client<br/>Workspace, target cultures, optional glossary"]

    subgraph local["Local machine - single-user .NET 10 service"]
        api["HTTP API<br/>127.0.0.1:5080"]
        worker["JobWorker<br/>Background job queue"]
        plan["PlanBuilder<br/>Inventory, TOM/TMDL and PBIR transformations"]
        translator["CachedTranslator<br/>Translation memory and structured-output validation"]
        validation["Offline validation<br/>TOM round-trip, DAX text, bindings, PBIR CLI"]
        deploy["DeploymentService<br/>Preflight, apply or restore, read-back verification"]
        storage[("App_Data<br/>Job states, original/candidate definitions,<br/>translation cache")]

        api --> worker
        worker -->|Preview| plan
        plan <--> translator
        plan --> validation
        worker <-->|Checkpoints and preview results| storage
        translator <-->|Cached translations| storage
        worker -->|Explicit apply or restore only| deploy
    end

    subgraph azure["Azure / Microsoft Fabric"]
        fabric["Fabric and Power BI REST APIs<br/>Workspace reports and semantic models"]
        foundry["Microsoft Foundry<br/>Azure OpenAI model deployment"]
    end

    caller -->|Create preview, inspect job or download bundle| api
    caller -->|Approve apply or request restore| api
    plan <-->|Read complete PBIR/TMDL definitions| fabric
    translator <-->|Cache misses: interface strings, context and glossary only| foundry
    deploy <-->|Update definitions, targeted refresh, read-back| fabric
```

1. **Preview:** the worker downloads definitions, retains the originals, extracts
   interface text and requests missing translations from Foundry. It builds and
   validates candidate definitions, then persists the preview and diagnostics.
   This phase does not update Fabric definitions.
2. **Apply:** an explicit request with the preview fingerprint triggers inventory
   and source-hash checks. Deployment updates models first, initializes a new
   `Report Text` table with a targeted refresh when needed, then updates reports.
   Read-back verifies the published definitions.
3. **Restore:** a separate explicit request restores the saved definitions,
   reports before models, after checking for subsequent user edits. This is not
   an atomic workspace transaction or a restoration of model data.

Outbound API calls use Microsoft Entra tokens through `DefaultAzureCredential`
(for example, an existing Azure CLI login). Full report/model definitions stay
between the local service and Fabric; Foundry receives only extracted interface
strings, context and glossary, not business data or complete definitions.
The local API is not an Azure-hosted agent or a public multi-user service.

## Run

Prerequisites:

- .NET 10 SDK.
- Node.js 20+ and the `powerbi-report-author` CLI from
  `@microsoft/powerbi-report-authoring-cli`, available on PATH.
- An existing Foundry Azure OpenAI deployment supporting strict structured
  outputs and the `/openai/v1/chat/completions` endpoint.
- An Azure CLI login for local use, or a configured service/managed identity
  supported by `DefaultAzureCredential`.
- Fabric permissions to list workspace items and read/update report and model
  definitions. For delegated authentication this typically includes workspace
  read and item read/write scopes. Service principals/managed identities need
  the applicable tenant settings and workspace access.
- Permission to invoke the model in Foundry, for example the applicable
  Cognitive Services OpenAI User role.
- A capacity supporting Power BI enhanced, table-scoped refresh when a new
  calculated text table must be initialized.

From this directory, in PowerShell:

```powershell
dotnet restore .\PowerBiLocalizer.slnx --locked-mode
dotnet test .\PowerBiLocalizer.slnx --no-restore

az login
$env:Foundry__Endpoint = "https://YOUR-RESOURCE.openai.azure.com/openai/v1/"
$env:Foundry__Deployment = "YOUR-DEPLOYMENT"
dotnet run --project .\src\PowerBiLocalizer.Api --no-launch-profile
```

The default address is `http://127.0.0.1:5080`; `GET /health` checks readiness.
The endpoint is the Azure OpenAI **inference** base URL, not a Foundry project
management URL. `Foundry__TokenScope` is configurable; its default is
`https://ai.azure.com/.default`.

For repeat local runs, the optional, source-control-excluded file
`src\PowerBiLocalizer.Api\appsettings.Local.json` can hold the non-secret
`Foundry` settings (`Endpoint`, `Deployment`, `TokenScope`, `CacheVersion`).
When this file has been configured, restart from this directory with:

```powershell
$env:DOTNET_ENVIRONMENT = "Local"
$env:AZURE_TOKEN_CREDENTIALS = "AzureCliCredential"
dotnet run --project .\src\PowerBiLocalizer.Api --configuration Release --no-launch-profile
```

This selects the existing Azure CLI login explicitly. Environment variables
such as `Foundry__Endpoint` still override the JSON configuration.

No Azure resources are provisioned by this project. The API is intentionally
single-user and loopback-only, with no public authentication surface. Hosting
it as a shared Azure service requires an authenticated front end and durable
shared job/storage orchestration; this implementation must not be exposed publicly.

## Preview a workspace

```powershell
$api = "http://127.0.0.1:5080"
$request = @{
    workspaceId = "YOUR-WORKSPACE-UUID"
    sourceCulture = "en-US"
    targetCultures = @("fr-FR", "es-ES", "it-IT", "pl-PL")
    glossary = @{
        "Revenue" = "Sales revenue, not profit"
        "Reseller" = "A business distributing products to customers"
    }
}
$job = Invoke-RestMethod "$api/jobs" -Method Post `
    -ContentType "application/json" -Body ($request | ConvertTo-Json -Depth 10)

Invoke-RestMethod "$api/jobs/$($job.id)"
$preview = Invoke-RestMethod "$api/jobs/$($job.id)/preview"
```

`POST /jobs` always creates a preview job and returns `202` with a job ID.
Poll the job until `PreviewReady`, `Blocked`, or `Failed`; creating a job
never updates Fabric definitions.

The preview contains changed part paths, translation/measure/binding counts,
blocking diagnostics, known baseline PBIR findings, and a `previewFingerprint`.
Download the original and candidate definitions for detailed inspection:

```powershell
Invoke-WebRequest "$api/jobs/$($job.id)/bundle" -OutFile ".\localization-review.zip"
```

The ZIP contains `original/<item-id>/...`, `candidate/<item-id>/...` and `job.json`.
Definitions can include connection details and model source queries: keep these
backups private. They are not backups of model data or credentials.

## Apply and restore

After the job reaches `PreviewReady`:

```powershell
$preview = Invoke-RestMethod "$api/jobs/$($job.id)/preview"
$apply = @{ previewFingerprint = $preview.previewFingerprint }
# Only if existing measures move: review consumers outside the workspace first.
# $apply.acknowledgeExternalConsumers = $true
Invoke-RestMethod "$api/jobs/$($job.id)/apply" -Method Post `
    -ContentType "application/json" -Body ($apply | ConvertTo-Json)
```

Application rechecks the inventory and source hashes, updates models first,
refreshes **only** the newly created `Report Text` table when required, then
updates dependent reports. Every upload includes the complete definition;
`.platform` is retained in backups but excluded from definition updates.
Accepted Fabric operations are polled rather than resubmitted.

Each write intent is persisted before its POST. Read-back verifies the applied
definition, allowing property ordering and engine-generated lineage on new
objects, while preserving existing lineage and business expressions.

```powershell
$restore = @{ previewFingerprint = $preview.previewFingerprint }
Invoke-RestMethod "$api/jobs/$($job.id)/restore" -Method Post `
    -ContentType "application/json" -Body ($restore | ConvertTo-Json)
```

Restoration preflights all relevant versions, restores reports before models,
and refuses to overwrite later user edits. There is no workspace-wide atomic
transaction or atomic Fabric compare-and-swap: concurrent editing must still be
avoided during the short read/write deployment window.

An interrupted or partially failed deployment becomes `NeedsAttention`.
It is **not** automatically retried after restart. Inspect its item states and
restore explicitly. Previews interrupted before deployment are rebuilt.

## Complete PowerShell example: preview and apply

Start the local API and configure its Fabric/Foundry authentication first, as
described under **Run**. Set the workspace UUID and target cultures below.
Running this example **publishes changes** after a successful preview.

```powershell
$ErrorActionPreference = "Stop"
$api = "http://127.0.0.1:5080"

$request = @{
    workspaceId = "YOUR-WORKSPACE-UUID"
    sourceCulture = "en-US"
    targetCultures = @("fr-FR", "es-ES", "it-IT", "pl-PL")
} | ConvertTo-Json

function Wait-LocalizationJob([string]$url) {
    $deadline = (Get-Date).AddHours(1)
    do {
        $state = Invoke-RestMethod $url -TimeoutSec 30
        Write-Host $state.status
        if ($state.status -notin @("Queued", "Analyzing", "Applying")) {
            return $state
        }
        if ((Get-Date) -ge $deadline) {
            throw "Wait timed out. Inspect $url before retrying; the job may still be running."
        }
        Start-Sleep -Seconds 10
    } while ($true)
}

$job = Invoke-RestMethod "$api/jobs" -Method Post `
    -ContentType "application/json" -Body $request -TimeoutSec 30
$url = "$api/jobs/$($job.id)"
Write-Host "Job URL: $url"
$preview = Wait-LocalizationJob $url
$preview.diagnostics | Format-Table code, blocking, message -Wrap | Out-Host
if ($preview.status -ne "PreviewReady") {
    throw "Preview stopped: $($preview.status). $($preview.error)"
}

Invoke-WebRequest "$url/bundle" -OutFile ".\localization-$($job.id).zip" -TimeoutSec 120
$apply = @{ previewFingerprint = $preview.previewFingerprint } | ConvertTo-Json
Invoke-RestMethod "$url/apply" -Method Post `
    -ContentType "application/json" -Body $apply -TimeoutSec 30 | Out-Null

$result = Wait-LocalizationJob $url
if ($result.status -ne "Applied") {
    throw "Deployment stopped: $($result.status). $($result.error). Inspect $url."
}
$result.items | Format-Table @{Name = "Name"; Expression = { $_.item.displayName }},
    deploymentState -AutoSize
```

The script saves the original/candidate bundle before applying and never retries
writes automatically. A timeout or HTTP error does not necessarily cancel the
job: inspect the printed job URL before retrying.
If existing measures must move, application requires a separate acknowledgement;
review external consumers and reuse the job with **Apply and restore** above.

## Localization behavior

- English (`en-US`) is the required source/default/fallback. Target cultures
  are configurable; the defaults are French, Spanish, Italian and Polish.
- Captions, existing descriptions and nonempty display folders are translated
  for tables, columns and business measures. Missing business descriptions are
  not invented. Existing translations and non-target cultures are preserved.
- Static textbox runs, visual titles and subtitles become measure references.
  Rich-text run styling is retained; separately styled runs are translated
  independently.
- Pure-string measures and string-only `SWITCH(USERCULTURE(), ...)` measures
  referenced as authored text are supported, including an existing `TEXT`.
  Existing names, annotations, format strings, lineage and language branches
  are retained. Arbitrary business string measures are not moved merely because
  they return a string.
- Matching report text reuses a measure in a hidden calculated `Report Text`
  table with a hidden technical column and hidden text measures.
- Generated titles/subtitles are resolved from included active themes and
  standard Cartesian, pie and donut chart projections (`Y`, `Y2`, `Category`,
  `Series`). Visible automatic subtitles receive explicit dynamic text and visibility.
- Automatic chart text translates a field-placeholder template, then inserts
  the exact caption of each referenced model field for that culture. Field
  names are not independently translated inside a whole sentence. Existing
  generated measures are repaired in place, retaining names, lineage and
  non-target language branches. An annotation retains the template and field
  identities so later caption edits propagate on the next run. Subsequent
  manual edits to an annotated measure are preserved and reported.
- Native field labels rely on model translations. Redundant projection caption
  overrides matching the exact source-language model caption are removed without
  changing query identifiers. Other explicit overrides are blocked rather than
  silently masking translations or discarding a custom business label.
- Technical identifiers, business calculations, relationships, source queries,
  binary resources, data values, page names, navigation, geometry and PBIR schema
  versions are preserved.
- Native page-tab names cannot be driven by DAX measures.

## Boundaries and validation

Unsupported artifacts, unresolved external model bindings, incompatible existing
`Report Text` tables, unsupported dynamic text and unsafe reference moves stop
the job without applying a partial preview. Qualified model-expression
dependencies and perspective references to moved measures are reported instead
of rewriting business logic.

Only the selected workspace is inventoried. Reports in other workspaces,
Excel clients and external DAX consumers are not discovered. Moving an existing
measure therefore requires `acknowledgeExternalConsumers: true` at apply time.

TOM deserialization and serialization validate TMDL round-trips. The service
checks generated text expressions for target languages and unsupported-language
fallback, validates report field bindings, and runs the PBIR CLI before/after
transformation. Pre-existing PBIR diagnostics remain visible; newly introduced
errors block application. Unreachable schemas still mean incomplete schema
coverage and are reported, not treated as a full schema-validation pass.

Actual locale-specific XMLA/DAX execution, translation linguistic quality and
browser rendering are **not** certified by these offline checks. The current
test suite exercises real TOM/PBIR transformations and the real PBIR CLI, with
simulated Fabric/Foundry responses and in-process HTTP API tests. An authenticated
workspace/Foundry integration test and browser review remain necessary before
production use.

## Storage and source layout

Jobs, original/candidate definitions and per-workspace translation memory live
under `src/PowerBiLocalizer.Api/App_Data` by default, excluded from source control.
Set `Localizer__DataDirectory` to choose another persistent location. A process
lease prevents multiple instances sharing this directory.

Translation cache keys include source text, semantic context, target languages,
glossary, endpoint/deployment and cache version. Set `Foundry__CacheVersion` to
invalidate cached translations after a deployment/prompt policy change.
Existing artifact translations always take precedence over generated ones.
Only extracted interface strings, context and glossary are sent to Foundry,
not the complete PBIR/TMDL or business data.

```text
src/PowerBiLocalizer.Core    Contracts, TOM/PBIR transforms, connectors, jobs
src/PowerBiLocalizer.Api     Local HTTP API and persistent background worker
tests/PowerBiLocalizer.Tests Engine, connectors, deployment and HTTP tests
```
