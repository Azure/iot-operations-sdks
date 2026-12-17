// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

struct UserType {}
fn decode_input(_input: &DataModel) -> UserType {
    UserType {}
}
#[allow(clippy::unnecessary_wraps)]
fn encode_output(input: DataModel, _user_output: UserType) -> Result<DataModel, Error> {
    Ok(input)
}
#[allow(clippy::unnecessary_wraps)]
#[azure_iot_operations_wasm_graph_wit::map_operator(
    decode = "decode_input",
    encode = "encode_output"
)]
fn test_map(_input: UserType) -> Option<UserType> {
    None
}

#[test]
fn test_integration_wit_bindgen() {}
