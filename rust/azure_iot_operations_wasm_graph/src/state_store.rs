// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

mod _gen {
    azure_iot_operations_wasm_graph_wit::wit_bindgen!("wasm-graph:processor/state-store-use");
}
pub use _gen::wasm_graph::processor::state_store::{del, get, set, vdel};
pub use _gen::wasm_graph::processor::state_store_types::*;

impl Default for SetOptions {
    fn default() -> Self {
        SetOptions {
            conditions: SetConditions::Unconditional,
            expires: None,
        }
    }
}
