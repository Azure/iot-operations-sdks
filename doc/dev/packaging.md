# Packaging

The following document contains developer information on packaging the various SDKs and tools in this repository.

## .NET

The Azure IoT Operations NuGet feed is configured to use the https://api.nuget.org/v3/index.json as an upstream feed. 

If you are receiving the following error, you may need to manually refresh the upstream dependencies to the Azure IoT Operations feed.

```output
Response status code does not indicate success: 401 (Unauthorized - No local versions of package '***'; please provide authentication to access versions from upstream that have not yet been saved to your feed.
```

To refresh the dependencies, execute the following:

1. Create a [personal access token](https://dev.azure.com/azure-iot-sdks/_usersSettings/tokens) with with `Packaging | Read & write` permissions.

1. Authenticate using the PAT you created:

    ```bash
    dotnet nuget update source AzureIoTOperations -u $USERNAME -p $PAT_TOKEN --store-password-in-clear-text
    ```

1. Restore the SDK project to pull dependencies from upstream:

    ```bash
    cd dotnet
    dotnet restore --no-cache
    ```

1. Repeat for the `codegen`:

    ```bash
    cd ../codegen
    dotnet restore --no-cache
    ```

1. Repeat for the `faultablemqttbroker`:

    ```bash
    cd ../eng/test/faultablemqttbroker/src/Azure.Iot.Operations.FaultableMqttBroker
    dotnet restore --no-cache
    ```

### Release to NuGet.org

The [.NET release pipeline](../../.pipelines/release-dotnet-azure-iot-operations-sdks.yml)
uses the same 1ES official template, Windows pool/image,
and `aio-sdk-esrp` variable group as the Rust release pipeline.
Configure `ESRP_NUGET_ORGANIZATION` in that group with the ESRP NuGet publisher
organization. The managed identity must also be authorized for NuGet signing
with certificate profile `CP-401405` and for NuGet package distribution.

1. Update each package's project version as needed and merge the changes.

1. For each package to release, create a tag using `dotnet/{package}/{version}`.
   The version must match that project's evaluated `PackageVersion`, including
   any prerelease suffix, on the branch or commit selected when queuing the
   pipeline. Tags may point to different commits, and packages may have different
   versions. The pipeline derives existing tag names; it does not create tags.

   | Package | Project |
   | --- | --- |
   | `mqtt` | `dotnet/src/Azure.Iot.Operations.Mqtt/Azure.Iot.Operations.Mqtt.csproj` |
   | `protocol` | `dotnet/src/Azure.Iot.Operations.Protocol/Azure.Iot.Operations.Protocol.csproj` |
   | `services` | `dotnet/src/Azure.Iot.Operations.Services/Azure.Iot.Operations.Services.csproj` |
   | `connector` | `dotnet/src/Azure.Iot.Operations.Connector/Azure.Iot.Operations.Connector.csproj` |
   | `templates` | `dotnet/templates/Azure.Iot.Operations.Templates.csproj` |
   | `protocolcompiler` | `wot-codegen/src/Azure.Iot.Operations.ProtocolCompiler/Azure.Iot.Operations.ProtocolCompiler.csproj` |

   For example: `dotnet/mqtt/1.2.1`. The DTDL-based compiler under `codegen/`,
   samples, tests, and internal tooling are not release targets. Project references
   are built as needed but are not published as separate packages.

1. Queue the pipeline with **Branch/tag** selecting the pipeline YAML revision
   and package version discovery source (`main` normally). In **Packages to release**
   (`packages`), select any subset
   of the packages above. At least one must be selected; none are selected by
   default. There are no release-tag inputs.

   Each selected package has an isolated build job that evaluates its project's
   `PackageVersion` using MSBuild on the selected pipeline source commit, derives
   `dotnet/{package}/{version}`, and checks out that tag before packaging.
   For example, an MQTT `PackageVersion` of `1.2.1` selects
   `dotnet/mqtt/1.2.1`. Prerelease suffixes and the templates project's explicit
   `PackageVersion` are respected. To release an older version, choose a pipeline
   source revision whose project files declare that version.

   **Dry run** (`dry_run`) defaults to `true`: build and package without signing
   or publishing. Both modes reject an empty selection and, for each selected
   package, require its derived tag to exist, verify the checkout matches that
   tag's commit, validate the tagged project's package ID and version against
   the discovery source, and inspect the resulting package identity. Run names
   identify the selected packages and mode; each package's log records its
   version, source commit, and pipeline YAML revision.

1. To publish, explicitly uncheck **Dry run**. The build signs each selected
   NuGet package with ESRP. Only after all selected packages build and sign
   successfully does the release stage submit them to NuGet.org, using a
   separate release job per package. Have another authorized approver with a
   SAW approve each release through its `ApprovalService` link in the final
   stage. Publication is not atomic: one package's release can fail after
   another has been published.

## Rust SDK

To issue a release for the Rust SDK:

1. Bump the selected crate's version as appropriate and merge the changes into main.

1. Create the tag for the commit hash according to the pattern: `rust/{mqtt|protocol|services|connector}/v{version}`. The version must match the selected crate's `Cargo.toml`, including any prerelease suffix.

1. Queue the pipeline configured from [the Rust release YAML](../../.pipelines/release-rust-azure-iot-operations-sdks.yml) using the parameters:
    - Use the built-in **Branch/tag** selector to choose the pipeline YAML revision (`main` normally). This selects the pipeline logic, not the SDK source to release; other pipeline branches are allowed.
    - Enter the tag you created in the previous step in **SDK release tag** (`tag`). The pipeline packages this tagged SDK source independently of the pipeline branch.
    - **Dry run** (`dry_run`) defaults to `true`: package without publishing. Uncheck it explicitly to release to crates.io.

   Run names include the crate, version, `dry-run` or `publish` mode, and build ID.
   The packaging log records the requested SDK tag, resolved SDK ref and commit,
   and pipeline YAML branch and commit.

   Both dry runs and publication verify that the SDK checkout matches the requested
   tag's commit and version.

1. During the run of the pipeline you will require someone other than yourself with a SAW to approve the release using the link provided from the `ApprovalService` in the final stage of the pipeline.
