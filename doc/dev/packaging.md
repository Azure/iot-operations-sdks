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

## Rust SDK

Rust SDK crates are versioned and released independently. For example, if
`wasm_graph_wit` changes but `wasm_graph` doesn't need that change, you can
release `wasm_graph_wit` alone.

Raise a dependency's minimum version in `Cargo.toml` only when the current
minimum no longer meets the crate's needs, such as when it uses a new API.
If the required version isn't on crates.io yet, publish the dependency first.
Follow only the parts of these chains where one crate needs another's changes:

- `mqtt` -> `protocol` -> `services` -> `connector`
- `wasm_graph_wit` -> `wasm_graph`

For each crate you need to release:

1. Bump the selected crate's version as appropriate and merge the changes into main.

1. Create the tag for the commit hash according to the pattern: `rust/{mqtt|protocol|services|connector|wasm_graph|wasm_graph_wit}/v{version}`. The version must match the selected crate's `Cargo.toml`, including any prerelease suffix.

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
