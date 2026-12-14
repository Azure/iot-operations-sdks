// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! APIs and operator macros for the preview WebAssembly graph contract.

pub mod command_invoker;
pub mod file_store;
pub mod logger;
pub mod metrics;
pub mod state_store;
pub mod macros {
    pub use azure_iot_operations_wasm_graph_wit::accumulate_operator;
    pub use azure_iot_operations_wasm_graph_wit::branch_operator;
    pub use azure_iot_operations_wasm_graph_wit::delay_operator;
    pub use azure_iot_operations_wasm_graph_wit::filter_operator;
    pub use azure_iot_operations_wasm_graph_wit::map_operator;
    pub use azure_iot_operations_wasm_graph_wit::trigger_delay_operator;
}
pub mod wit {
    pub use azure_iot_operations_wasm_graph_wit::default_wit_path;
    pub use azure_iot_operations_wasm_graph_wit::get_api_version;
    pub use azure_iot_operations_wasm_graph_wit::wasmtime_bindgen;
    pub use azure_iot_operations_wasm_graph_wit::wit_bindgen;
    pub use azure_iot_operations_wasm_graph_wit::with_default_path;
}
pub mod edge_registry;
#[deprecated(
    note = "use `edge_registry` instead; the host serves `schema_registry` from Edge Registry"
)]
pub mod schema_registry;
