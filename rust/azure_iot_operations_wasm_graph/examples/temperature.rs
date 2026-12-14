// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! This WebAssembly map operator converts Fahrenheit readings to Celsius in MQTT
//! messages. It updates `temperature.value` and `temperature.unit` in the JSON
//! payload, leaving other fields and message metadata unchanged.

// Native tests call the operator directly, but only WebAssembly can link its component exports.
#[cfg(any(target_arch = "wasm32", test))]
#[azure_iot_operations_wasm_graph::macros::map_operator]
fn fahrenheit_to_celsius(input: DataModel) -> Result<DataModel, Error> {
    let DataModel::Message(mut message) = input else {
        return Err(Error {
            message: "Expected an MQTT message".into(),
        });
    };

    let mut payload: serde_json::Value =
        serde_json::from_slice(&message.payload.read()).map_err(|err| Error {
            message: format!("Invalid JSON payload: {err}"),
        })?;

    let Some(fahrenheit) = payload["temperature"]["value"].as_f64() else {
        return Err(Error {
            message: "Expected a number at temperature.value".into(),
        });
    };
    if payload["temperature"]["unit"] != "F" {
        return Err(Error {
            message: "Expected temperature.unit to be \"F\"".into(),
        });
    }

    payload["temperature"]["value"] = ((fahrenheit - 32.0) / 1.8).into();
    payload["temperature"]["unit"] = "C".into();

    let bytes = serde_json::to_vec(&payload).map_err(|err| Error {
        message: format!("Failed to encode JSON payload: {err}"),
    })?;
    message.payload = BufferOrBytes::Bytes(bytes);
    Ok(DataModel::Message(message))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn message(payload: &str) -> DataModel {
        DataModel::Message(Message {
            timestamp: Timestamp {
                timestamp: Duration::ZERO.into(),
                counter: 0,
                node_id: BufferOrString::String("sensor-1".into()),
            },
            topic: BufferOrBytes::Bytes(b"sensors/inlet".to_vec()),
            content_type: Some(BufferOrString::String("application/json".into())),
            payload: BufferOrBytes::Bytes(payload.as_bytes().to_vec()),
            properties: MessageProperties {
                user_properties: Vec::new(),
            },
            schema: None,
        })
    }

    #[test]
    fn converts_fahrenheit_and_preserves_other_data() {
        let input = message(r#"{"temperature":{"value":77,"unit":"F"},"humidity":60}"#);
        let DataModel::Message(output) = fahrenheit_to_celsius(input).unwrap() else {
            panic!("Expected an MQTT message");
        };

        assert_eq!(output.topic.read(), b"sensors/inlet");
        let payload: serde_json::Value = serde_json::from_slice(&output.payload.read()).unwrap();
        assert_eq!(
            payload,
            json!({"temperature": {"value": 25.0, "unit": "C"}, "humidity": 60})
        );
    }

    #[test]
    fn rejects_invalid_payloads_and_non_fahrenheit_readings() {
        for payload in [
            "invalid JSON",
            r#"{"temperature":{"value":"hot","unit":"F"}}"#,
            r#"{"temperature":{"value":25,"unit":"C"}}"#,
        ] {
            assert!(
                fahrenheit_to_celsius(message(payload)).is_err(),
                "{payload}"
            );
        }
    }
}
