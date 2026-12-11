// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// Component export names are only valid when linking for WebAssembly.
#[cfg(target_arch = "wasm32")]
#[azure_iot_operations_wasm_graph::macros::map_operator]
fn passthrough(input: DataModel) -> Result<DataModel, Error> {
    Ok(input)
}
