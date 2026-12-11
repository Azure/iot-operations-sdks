// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

mod test_map {
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::map_operator]
    fn test_map(input: DataModel) -> Result<DataModel, Error> {
        Ok(input)
    }
}

mod test_filter {
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::filter_operator]
    fn test_filter(_input: DataModel) -> Result<bool, Error> {
        Ok(true)
    }
}

mod test_branch {
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::branch_operator]
    fn test_branch(_timestamp: HybridLogicalClock, _message: DataModel) -> Result<bool, Error> {
        Ok(false)
    }
}

mod test_delay {
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::delay_operator]
    fn test_delay(
        _data: DataModel,
        timestamp: HybridLogicalClock,
    ) -> Result<HybridLogicalClock, Error> {
        Ok(timestamp)
    }
}

mod test_accumulate {
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::accumulate_operator]
    fn test_accumulate(staged: DataModel, _input: Vec<DataModel>) -> Result<DataModel, Error> {
        Ok(staged)
    }
}

#[test]
fn test_integration_wit_bindgen() {}
