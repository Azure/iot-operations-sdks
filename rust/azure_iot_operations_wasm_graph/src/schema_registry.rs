// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

mod _gen {
    azure_iot_operations_wasm_graph_wit::wit_bindgen!("wasm-graph:processor/schema-registry-use");
}

pub use _gen::wasm_graph::processor::schema_registry::*;
