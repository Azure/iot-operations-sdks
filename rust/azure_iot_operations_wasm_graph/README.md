# Azure IoT Operations - WebAssembly Graph Modules

Use `azure_iot_operations_wasm_graph` to transform, filter, and route telemetry
in Azure IoT Operations data flow graphs.

[Examples](examples) |
[API reference](https://docs.rs/azure_iot_operations_wasm_graph) |
[Interface definitions](../azure_iot_operations_wasm_graph_wit/graph)

> [!NOTE]
> This preview includes Edge Registry and File Store. Modules that use these
> interfaces require a host that supports the preview contract.

## Overview

Azure IoT Operations loads your WebAssembly module and calls the operators you
define. Your module doesn't need a `main` function.

- Use `macros` to define map, filter, branch, accumulate, delay, and trigger-delay operators.
- Use `state_store`, `edge_registry`, and `command_invoker` to access stored
  state, look up registry resources, and call services.
- Use `file_store` to read and write files in stores configured by the host.
- Use `logger` and `metrics` to monitor your module.
- Use `wit` to generate bindings or check the interface version.

The `schema_registry` API is deprecated in this preview. Use `edge_registry` instead.

## Building a module

Start with a Rust library project and Rust 1.88 or later. Add the following
settings to `Cargo.toml`. Replace `<preview version>` with the full prerelease
version from crates.io, including the beta suffix. Select the same version in
the API reference. Cargo doesn't select prereleases by default.

```toml
[lib]
crate-type = ["cdylib"]

[dependencies]
azure_iot_operations_wasm_graph = "=<preview version>"
wit-bindgen = "0.41"
```

The `cdylib` crate type lets you build a component that the host can load.
Declare `wit-bindgen` directly because the operator macros generate calls to it.

In `src/lib.rs`, define a map operator. This one returns each input unchanged:

```rust
#[azure_iot_operations_wasm_graph::macros::map_operator]
fn passthrough(input: DataModel) -> Result<DataModel, Error> {
    Ok(input)
}
```

The macro generates the operator's bindings, including `DataModel` and `Error`.
Install the WASI component target and build the module:

```bash
rustup target add wasm32-wasip2
cargo build --release --target wasm32-wasip2
```

### Unreleased builds

To use an unreleased build instead, specify the repository revision in
`Cargo.toml`, replacing `<commit SHA>` with the commit you want:

```toml
[dependencies]
azure_iot_operations_wasm_graph = { git = "https://github.com/Azure/iot-operations-sdks.git", rev = "<commit SHA>" }
wit-bindgen = "0.41"
```

## Example: Convert Fahrenheit to Celsius

The [temperature map operator](examples/temperature.rs) reads an MQTT message's
JSON payload and converts the temperature from Fahrenheit to Celsius. It preserves
other JSON fields and the message's topic, timestamp, and properties.

Input:

```json
{"temperature": {"value": 77, "unit": "F"}, "humidity": 60}
```

Output:

```json
{"temperature": {"value": 25.0, "unit": "C"}, "humidity": 60}
```

The operator returns an error if the input isn't a message or the payload isn't
valid JSON with a numeric `temperature.value` and `temperature.unit` set to `"F"`.
If you copy this example into your own module, add `serde_json = "1"` to its
dependencies.

To build the included example, run this command from the SDK's `rust` directory:

```bash
cargo build --release --package azure_iot_operations_wasm_graph \
    --example temperature --target wasm32-wasip2
```

The example component is written to
`target/wasm32-wasip2/release/examples/temperature.wasm`.

## Host compatibility

The Azure IoT Operations host must support the interfaces your module imports.
Use `azure_iot_operations_wasm_graph::wit::get_api_version!()` to read the
`wasm-graph:processor` version declared in the bundled
[processor.wit](../azure_iot_operations_wasm_graph_wit/graph/processor.wit).
The macro runs at compile time and doesn't query the deployed host.
