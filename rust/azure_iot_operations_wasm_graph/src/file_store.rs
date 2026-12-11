// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

//! Guest-side wrappers for the file-store WIT interface.
//!
//! WASM modules use this module to call `get` and `set` on a host-managed
//! file store. Each store has a `store-id` (selector) chosen by the host;
//! within a store, modules identify files by `reference-id` (a file name,
//! no path separators).

mod _gen {
    azure_iot_operations_wasm_graph_wit::wit_bindgen!("wasm-graph:processor/file-store-use");
}

pub use _gen::wasm_graph::processor::file_store_types::FileStoreError;

use _gen::wasm_graph::processor::file_store;

/// Read the contents of `reference_id` from the file store identified by
/// `store_id`.
///
/// # Arguments
/// * `store_id` - The host-configured file store to read from.
/// * `reference_id` - The file name to read. Must not contain path separators.
///
/// # Returns
/// The file contents on success, or a [`FileStoreError`] describing why the read failed.
///
/// # Errors
/// Returns [`FileStoreError`] if the host cannot read the requested file.
pub fn get(store_id: &str, reference_id: &str) -> Result<Vec<u8>, FileStoreError> {
    file_store::get(store_id, reference_id)
}

/// Write `data` to `reference_id` in the file store identified by `store_id`.
///
/// # Arguments
/// * `store_id` - The host-configured file store to write to.
/// * `reference_id` - The file name to write. Must not contain path separators.
/// * `data` - The bytes to write.
///
/// # Returns
/// `Ok(())` on success, or a [`FileStoreError`] describing why the write failed.
///
/// # Errors
/// Returns [`FileStoreError`] if the host cannot write the requested file.
pub fn set(store_id: &str, reference_id: &str, data: &[u8]) -> Result<(), FileStoreError> {
    file_store::set(store_id, reference_id, data)
}
