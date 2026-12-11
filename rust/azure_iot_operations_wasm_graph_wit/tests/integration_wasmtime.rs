// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

mod mod1 {
    azure_iot_operations_wasm_graph_wit::wasmtime_bindgen!("wasm-graph:processor/host");
}

mod mod2 {
    #[azure_iot_operations_wasm_graph_wit::with_default_path]
    wasmtime::component::bindgen!("wasm-graph:processor/host");
}

#[test]
fn test_integration_wasmtime_bindgen() {
    assert_eq!(
        azure_iot_operations_wasm_graph_wit::get_api_version!(),
        "1.8.0"
    );
}
