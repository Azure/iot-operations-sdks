# Azure IoT Operations WASM graph WIT

WebAssembly Interface Types (WIT) definitions and procedural macros for Azure IoT
Operations graph modules. Most module authors should depend on the
[guest crate](../azure_iot_operations_wasm_graph), which re-exports the operator and
binding helpers.

## Contents

- [graph/](graph): the complete `wasm-graph:processor@1.7.2` interface package.
- Operator attribute macros for map, filter, branch, accumulate, delay, and
  trigger-delay modules.
- `wit_bindgen!`, `wasmtime_bindgen!`, and `with_default_path`: helpers that invoke
  the consumer's binding generator with this package's WIT directory.
- `default_wit_path!` and `get_api_version!`: access to the bundled definitions'
  location and interface version.

Binding helpers use the packaged `graph/` directory by default. `SDK_WIT_PATH`
can override the directory used for binding generation.

The binding generators themselves must be dependencies of the consuming crate:
`wit-bindgen` for guest bindings, or Wasmtime with component-model support for
host bindings.

## Compatibility and tests

This crate was renamed from `wasm_graph_sdk_wit`. Crate version `1.7.7` bundles
the preview processor contract, including Edge Registry and File Store.
`get_api_version!()` returns the WIT version (`1.7.2`), not the crate version.
The generated `wasm_graph::processor` namespace is unchanged.

The host-binding integration test uses Wasmtime 38.0.4 on Rust 1.88 (the SDK's
MSRV). On stable Rust, CI selects Wasmtime 48.0.8 to match the AIO host. Both
configurations generate host bindings without executing a WebAssembly module.

Wasmtime is a development dependency only; `wasmtime_bindgen!` invokes the
consuming host's own `wasmtime::component::bindgen!`. The test dependency does
not select or downgrade the runtime deployed by AIO.

Run the existing native tests from the Rust workspace:

```bash
cargo test --package azure_iot_operations_wasm_graph_wit --all-features
```
