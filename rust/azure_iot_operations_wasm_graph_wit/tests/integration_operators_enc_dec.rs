// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

mod test_map {
    struct UserType {}
    fn decode_input(_input: &DataModel) -> UserType {
        UserType {}
    }
    #[allow(clippy::unnecessary_wraps)]
    fn encode_output(input: DataModel, _user_output: UserType) -> Result<DataModel, Error> {
        Ok(input)
    }
    #[azure_iot_operations_wasm_graph_wit::map_operator(
        decode = "decode_input",
        encode = "encode_output"
    )]
    fn test_map(input: UserType) -> UserType {
        input
    }
}

mod test_filter {
    struct UserType {}
    fn decode_input(_input: &DataModel) -> UserType {
        UserType {}
    }
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::filter_operator(decode = "decode_input")]
    fn test_filter(_input: UserType) -> Result<bool, Error> {
        Ok(true)
    }
}

mod test_branch {
    struct UserType {}
    fn decode_input(_input: &DataModel) -> UserType {
        UserType {}
    }
    #[allow(clippy::unnecessary_wraps)]
    #[azure_iot_operations_wasm_graph_wit::branch_operator(decode = "decode_input")]
    fn test_branch(_timestamp: HybridLogicalClock, _message: UserType) -> Result<bool, Error> {
        Ok(false)
    }
}

#[test]
fn test_integration_wit_bindgen() {}
