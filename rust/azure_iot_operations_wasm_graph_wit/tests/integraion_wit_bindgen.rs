// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

mod mod1 {
    azure_iot_operations_wasm_graph_wit::wit_bindgen!("wasm-graph:processor/logger-use");
}

mod mod2 {
    #[azure_iot_operations_wasm_graph_wit::with_default_path]
    wit_bindgen::generate!("wasm-graph:processor/logger-use");
}

mod mod3 {
    #[azure_iot_operations_wasm_graph_wit::with_default_path]
    wit_bindgen::generate!({world: "wasm-graph:processor/logger-use"});
}

#[test]
fn test_integration_wit_bindgen() {}
