# WebAssembly graph modules for Azure IoT Operations

Guest-side APIs and operator macros for building WebAssembly modules for Azure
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

From the SDK's Rust workspace, build the included
[pass-through example](examples/passthrough.rs):

```bash
cargo build --release --package azure_iot_operations_wasm_graph \
    --example passthrough --target wasm32-wasip2
```

The example component is written to
`target/wasm32-wasip2/release/examples/passthrough.wasm`.

## APIs

- `macros`: map, filter, branch, accumulate, delay, and trigger-delay operators.
- `command_invoker`, `state_store`, `edge_registry`, `file_store`, `logger`, and
  `metrics`: guest access to services exposed by the AIO host.
- `wit`: binding-generation helpers and the bundled interface version.
- `schema_registry`: deprecated compatibility API; use `edge_registry` instead.

## Migration from `wasm_graph_sdk`

Replace the dependency and Rust import name with
`azure_iot_operations_wasm_graph`. Remove the old feed's `registry` field from
this dependency; publication of the renamed packages is separate from the source
migration.

The version remains `1.8.0`. The
[bundled WIT definitions](../azure_iot_operations_wasm_graph_wit/graph) retain the
`wasm-graph:processor@1.8.0` contract and generated `wasm_graph::processor`
namespace. Do not rename those interface identifiers when updating Cargo imports.

Wasmtime is only a development dependency of the companion
[WIT crate](../azure_iot_operations_wasm_graph_wit). Its test version does not
change the runtime deployed by AIO or add a runtime dependency to guest modules.
