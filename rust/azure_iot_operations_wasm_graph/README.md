# WebAssembly graph modules for Azure IoT Operations

APIs and operator macros for building WebAssembly graph modules for Azure
IoT Operations. This crate does not include a WebAssembly runtime or a graph
host. The resulting modules require the compatible host provided by Azure IoT
Operations.

## Building a module

To use an unreleased version of the crate, reference a reviewed commit:

```toml
[lib]
crate-type = ["cdylib"]

[dependencies]
azure_iot_operations_wasm_graph = { git = "https://github.com/Azure/iot-operations-sdks.git", rev = "<commit SHA>" }
wit-bindgen = "0.38"
```

The operator macros generate calls to `wit-bindgen`, so the module must declare
that dependency directly.

Create a pass-through map operator:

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

From the SDK's Rust workspace, run the tests natively and build the component:

```bash
cargo test --package azure_iot_operations_wasm_graph --example temperature
cargo build --release --package azure_iot_operations_wasm_graph \
    --example temperature --target wasm32-wasip2
```

The example component is written to
`target/wasm32-wasip2/release/examples/temperature.wasm`.

## APIs

- `macros`: map, filter, branch, accumulate, delay, and trigger-delay operators.
- `command_invoker`, `state_store`, `schema_registry`, `logger`, and `metrics`:
  access to services exposed by the AIO host.
- `wit`: binding-generation helpers and the bundled interface version.

## Migration from `wasm_graph_sdk`

Replace the dependency and Rust import name with
`azure_iot_operations_wasm_graph`. Remove the old feed's `registry` field from
this dependency; publication of the renamed packages is separate from the source
migration.

Crate version `1.6.7` targets the generally available
[`wasm-graph:processor@1.6.2` contract](../azure_iot_operations_wasm_graph_wit/graph).
The generated `wasm_graph::processor` namespace is unchanged. Do not rename
those interface identifiers when updating Cargo imports.

Wasmtime is only a development dependency of the companion
[WIT crate](../azure_iot_operations_wasm_graph_wit). Its test version does not
change the runtime deployed by AIO or add a runtime dependency to guest modules.
