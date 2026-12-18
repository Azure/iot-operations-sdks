# Azure IoT Operations - WebAssembly Graph Interfaces

This crate provides the WebAssembly Interface Types (WIT) definitions that
describe how a graph module exchanges data with the Azure IoT Operations host.

[Interface definitions](graph) |
[API reference](https://docs.rs/azure_iot_operations_wasm_graph_wit) |
[Example module](../azure_iot_operations_wasm_graph/examples/temperature.rs)

## Overview

If you're writing a module, install
[`azure_iot_operations_wasm_graph`](../azure_iot_operations_wasm_graph/README.md#building-a-module)
from crates.io.
It re-exports the operator macros under `macros` and the binding helpers under
`wit`, so you don't need to add this crate separately.

## Generating bindings

If you're generating bindings directly, add the WIT crate to `Cargo.toml`.
Replace `<preview version>` with the full prerelease version from crates.io
for the contract your host supports. Select the same version on docs.rs.

```toml
[dependencies]
azure_iot_operations_wasm_graph_wit = "=<preview version>"
```

- For module bindings, add `wit-bindgen` to your dependencies and use `wit_bindgen!`.
- For host bindings, add `wasmtime` with component model support and use `wasmtime_bindgen!`.
- If you call either generator directly, use `#[with_default_path]` to supply the
  WIT directory.

The helpers use the bundled `graph/` directory by default. To use a different
directory, set `SDK_WIT_PATH` at build time. `default_wit_path!()` returns the
selected path.

## Host compatibility

[processor.wit](graph/processor.wit) declares the `wasm-graph:processor` package
version and lists the interfaces the host provides under `world host`.
This preview includes [Edge Registry](graph/edge_registry.wit) and
[File Store](graph/file_store.wit).

`get_api_version!()` always reads the bundled package version. If you set
`SDK_WIT_PATH`, check the package declaration in your custom WIT files instead.
