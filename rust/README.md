# Azure IoT Operations Rust SDK

Use these crates to build edge applications, connectors, and WebAssembly modules for Azure IoT Operations.

## Overview

The following Azure IoT Operations crates are available:

| Crate | API | Description |
|-|-|-|
| [**azure_iot_operations_mqtt**](azure_iot_operations_mqtt) | [:link:](https://docs.rs/azure_iot_operations_mqtt) | MQTTv5 client library for decoupled asynchronous applications |
| [**azure_iot_operations_protocol**](azure_iot_operations_protocol) | [:link:](https://docs.rs/azure_iot_operations_protocol) | Utilities for using the Azure IoT Operations Protocol (RPC, Telemetry) |
| [**azure_iot_operations_services**](azure_iot_operations_services) | [:link:](https://docs.rs/azure_iot_operations_services) | Clients for using services of Azure IoT Operations |
| [**azure_iot_operations_connector**](azure_iot_operations_connector) | [:link:](https://docs.rs/azure_iot_operations_connector) | Library and Traits for building Azure IoT Operations Connectors |
| [**azure_iot_operations_wasm_graph**](azure_iot_operations_wasm_graph) | [:link:](https://docs.rs/azure_iot_operations_wasm_graph) | APIs and operator macros for building WebAssembly graph modules for Azure IoT Operations |
| [**azure_iot_operations_wasm_graph_wit**](azure_iot_operations_wasm_graph_wit) | [:link:](https://docs.rs/azure_iot_operations_wasm_graph_wit) | WIT interfaces and binding-generation macros for WebAssembly graph modules |

## Getting started

1. To set up your cluster and install Azure IoT Operations, refer to the [setup guide](/doc/setup.md)

1. Check out the available [Rust samples](#samples)

1. Read through [Deploy the application](/doc/edge_application/deploy.md) for building and deploying the container to your K8s cluster

## Installing the crates

We recommend using Ubuntu or Debian for developing your applications. The instructions below may require modifications for other Linux distributions.

1. Install the SSL toolkit:

    ```bash
    sudo apt-get install libssl-dev pkg-config
    ```

2. Add the crates you wish to use to your application's `Cargo.toml`:

    ```toml
    [dependencies]
    azure_iot_operations_mqtt = { version = "<version>" }
    azure_iot_operations_protocol = { version = "<version>" }
    azure_iot_operations_services = { version = "<version>" }
    azure_iot_operations_connector = { version = "<version>" }
    ```

For a WebAssembly module, follow the [WASM graph setup instructions](azure_iot_operations_wasm_graph/README.md#building-a-module)
to install `azure_iot_operations_wasm_graph` and `wit-bindgen` from crates.io.
The graph crate includes the WIT bindings, so you don't need a separate WIT dependency.
To view preview APIs on docs.rs, select the matching preview version.

### Unreleased builds

> [!CAUTION]
> Using unreleased builds is not recommended unless directed by the development team, as functionality may not work correctly and no support will be provided.

Take a dependency on the crates you wish to use in your applications `Cargo.toml`, specifying the commit SHA of the nightly build you want:

   ```toml
   [dependencies]
   azure_iot_operations_mqtt = { git = "https://github.com/Azure/iot-operations-sdks.git", rev = "<commit SHA here>"}
   azure_iot_operations_protocol = { git = "https://github.com/Azure/iot-operations-sdks.git", rev = "<commit SHA here>" }
   azure_iot_operations_services = { git = "https://github.com/Azure/iot-operations-sdks.git", rev = "<commit SHA here>" }
   azure_iot_operations_connector = { git = "https://github.com/Azure/iot-operations-sdks.git", rev = "<commit SHA here>" }
   ```

> [!NOTE]
> * Referencing different release tags can create dependency issues, it's recommended to use a common SHA across the packages.

To build a WebAssembly module with unreleased crates, follow the
[instructions for unreleased WASM graph builds](azure_iot_operations_wasm_graph/README.md#unreleased-builds).

## Samples

> [!CAUTION]
>
> The samples and tutorials provided in this repository are for **demonstration purposed only**, and should not be deployed to a production system or included within an application without a full understanding of how they operate.
>
> Additionally some samples may use a username and password for authentication. This is used for sample simplicity and a production system should use a robust authentication mechanism such as certificates.

### WebAssembly modules

Use the [WASM graph crate](azure_iot_operations_wasm_graph) to process telemetry
in a data flow graph. Follow the
[temperature conversion example](azure_iot_operations_wasm_graph/README.md#example-convert-fahrenheit-to-celsius)
to build a `.wasm` component that Azure IoT Operations loads and runs.

### Crate samples

The following crates include native applications you can run with Cargo:

1. [MQTT samples](/rust/azure_iot_operations_mqtt/examples)
1. [Protocol samples](/rust/azure_iot_operations_protocol/examples)
1. [Services samples](/rust/azure_iot_operations_services/examples)
1. [Connector samples](/rust/azure_iot_operations_connector/examples)

Run the sample, substituting the sample name of your choice:

```bash
cargo run --example <sample name>
```

> [!TIP]
> Do **not** include the `.rs` extension in the sample name.

### SDK samples

There are also higher-level samples that show a set of related applications that can be built using the various components of the Rust SDK. They can be found in the [sample_applications](./sample_applications) directory.
