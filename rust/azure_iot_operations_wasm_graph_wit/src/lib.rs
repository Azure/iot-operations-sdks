// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

use proc_macro::TokenStream;
use proc_macro2::{Delimiter, Group, TokenStream as TokenStream2};
use quote::{quote, ToTokens};
use syn::parse::{Parse, ParseStream, Result};
use syn::{parse_macro_input, Ident, ItemFn};

use std::{env, path::PathBuf};

// --------------------- WIT Path ---------------------

const CARGO_MANIFEST_DIR: &str = env!("CARGO_MANIFEST_DIR");
const PROCESSOR_WIT: &str = include_str!("../graph/processor.wit");

/// WIT path adding macro
/// It accepts following input (the path must not be assigned):
/// - `wit_bindgen::generate!("world_name");`
/// - `wit_bindgen::generate!({world: "world_name"});`
/// - `wit_bindgen::generate!({world: "world_name"}, with: {...});`
/// - `wasmtime::component::bindgen!("world_name");`
/// - `wasmtime::component::bindgen!({world: "world_name", with: {...}});`
///
/// The path is added with the default crate wit path (`sdk_wit_path/graph`).
#[proc_macro_attribute]
pub fn with_default_path(attr: TokenStream, item: TokenStream) -> TokenStream {
    with_default_path2(attr.into(), item.into()).into()
}
fn with_default_path2(_attr: TokenStream2, item: TokenStream2) -> TokenStream2 {
    let path = get_default_wit_path();
    let wit_path = syn::LitStr::new(&path, proc_macro2::Span::call_site());
    let item = syn::parse2::<syn::Item>(item).unwrap();
    let item = match item {
        syn::Item::Macro(item) => {
            let mut new_mac = item.mac.clone();
            // Check if the macro path is `wit_bindgen::generate` or `wasmtime::component::bindgen`, otherwise return the item as it is
            let path = new_mac.path.clone().to_token_stream().to_string();
            if path != "wasmtime :: component :: bindgen" && path != "wit_bindgen :: generate" {
                return quote!(#item);
            }

            // Check if the macro token is just only `"world_name"`, if so add the default wit path to the macro
            if let proc_macro2::TokenTree::Literal(lit) =
                &new_mac.tokens.clone().into_iter().next().unwrap()
            {
                let tokens = quote!(#lit in #wit_path);
                let tokens = syn::parse2(tokens).unwrap();
                new_mac.tokens = tokens;
            }
            // Check if the macro is `wasmtime::component::bindgen!({world: "world_name", with: {...}});`,
            // if so add the path field and valued by default wit path
            else if let proc_macro2::TokenTree::Group(group) =
                &new_mac.tokens.clone().into_iter().next().unwrap()
            {
                if group.delimiter() == Delimiter::Brace {
                    let mut new_tokens = Vec::new();
                    let mut path_added = false;
                    let mut end_with_comma = false;
                    for token in group.clone().stream() {
                        end_with_comma = false;
                        if let proc_macro2::TokenTree::Punct(punct) = &token {
                            if punct.to_string() == "," {
                                end_with_comma = true;
                            }
                        }
                        if let proc_macro2::TokenTree::Ident(ident) = &token {
                            if *ident == "path" {
                                path_added = true;
                            }
                        }
                        new_tokens.push(token);
                    }
                    if !path_added {
                        if !end_with_comma {
                            new_tokens.extend(quote!(,));
                        }
                        new_tokens.extend(quote!(path: #wit_path));
                    }
                    new_mac.tokens =
                        Group::new(Delimiter::Brace, TokenStream2::from_iter(new_tokens))
                            .into_token_stream();
                }
            }

            // otheriwse return the item as it is

            syn::Item::Macro(syn::ItemMacro {
                attrs: item.attrs,
                ident: item.ident,
                mac: new_mac,
                semi_token: item.semi_token,
            })
        }
        _ => item,
    };
    quote!(#item)
}

/// WASMTIME bindgen macro
/// `wasmtime_bindgen!(world_name)` -> `wasmtime::component::bindgen!(world_name in default_wit_path);`
#[proc_macro]
pub fn wasmtime_bindgen(input: TokenStream) -> TokenStream {
    wasmtime_bindgen2(input.into()).into()
}
fn wasmtime_bindgen2(input: TokenStream2) -> TokenStream2 {
    let host_name = syn::parse2::<syn::LitStr>(input).unwrap();
    let wit_path = get_default_wit_path();
    let wit_path = syn::LitStr::new(&wit_path, proc_macro2::Span::call_site());
    quote!(wasmtime::component::bindgen!(#host_name in #wit_path);)
}

/// WIT-BINDGEN bindgen macro
/// `wit_bindgen!(world_name)` -> `wit_bindgen::generate!(world_name in default_wit_path);`
#[proc_macro]
pub fn wit_bindgen(input: TokenStream) -> TokenStream {
    wit_bindgen2(input.into()).into()
}
fn wit_bindgen2(input: TokenStream2) -> TokenStream2 {
    let world_name = syn::parse2::<syn::LitStr>(input).unwrap();
    let wit_path = get_default_wit_path();
    let wit_path = syn::LitStr::new(&wit_path, proc_macro2::Span::call_site());
    quote!(wit_bindgen::generate!(#world_name in #wit_path);)
}

/// Return the path to wit file/directory
/// env `WIT_PATH` is used to set the path to wit directory, else
/// `CARGO_MANIFEST_DIR` is used to build the path to wit directory (`graph/`)
#[proc_macro]
pub fn default_wit_path(_input: TokenStream) -> TokenStream {
    default_wit_path2().into()
}
fn default_wit_path2() -> TokenStream2 {
    let path = get_default_wit_path();
    let path = syn::LitStr::new(&path, proc_macro2::Span::call_site());
    quote!(#path)
}
// Return the path to wit file/directory
// env `SDK_WIT_PATH` is used to set the path to wit directory, else
// `CARGO_MANIFEST_DIR` is used to build the path to wit directory (`graph/`)
fn get_default_wit_path() -> String {
    if let Ok(sdk_wit_path) = std::env::var("SDK_WIT_PATH") {
        return sdk_wit_path;
    }
    PathBuf::from(CARGO_MANIFEST_DIR)
        .join("graph")
        .to_str()
        .unwrap()
        .to_string()
}

/// Return the `api_version`, that is, the version of wit from processor.wit file
///
/// # Panics
/// Panics during macro expansion if the bundled WIT package declaration is invalid.
#[proc_macro]
pub fn get_api_version(_input: TokenStream) -> TokenStream {
    let package = PROCESSOR_WIT.lines().next().unwrap_or_default().trim();
    let version = package
        .strip_prefix("package wasm-graph:processor@")
        .and_then(|package| package.strip_suffix(';'))
        .unwrap_or_else(|| {
            panic!("processor.wit must start with 'package wasm-graph:processor@<version>;'")
        });
    let version = syn::LitStr::new(version, proc_macro2::Span::call_site());
    quote!(#version).into()
}

// --------------------- Operators ---------------------
struct OperatorInput {
    func: ItemFn,
}
impl Parse for OperatorInput {
    fn parse(input: ParseStream<'_>) -> Result<Self> {
        let func: ItemFn = input.parse()?;
        Ok(OperatorInput { func })
    }
}
impl OperatorInput {
    #[allow(dead_code)]
    fn func(&self) -> &ItemFn {
        &self.func
    }
    #[allow(dead_code)]
    fn name(&self) -> &syn::Ident {
        &self.func.sig.ident
    }
    #[allow(dead_code)]
    fn input_type(&self) -> &syn::Type {
        let func_inputs = &self.func.sig.inputs;
        let func_input = func_inputs.first().unwrap();
        match func_input {
            syn::FnArg::Typed(pat_type) => &pat_type.ty,
            syn::FnArg::Receiver(_) => panic!("Expected a function argument"),
        }
    }
    #[allow(dead_code)]
    fn input_type_is(&self, ty: &str) -> bool {
        let input_type = self.input_type();
        match input_type {
            syn::Type::Path(type_path) => {
                let path = &type_path.path;
                let segments = &path.segments;
                let segment = segments.first().unwrap();
                let ident = &segment.ident;
                ident == ty
            }
            _ => false,
        }
    }
    #[allow(dead_code)]
    fn output_type(&self) -> &syn::Type {
        let func_output = &self.func.sig.output;
        match func_output {
            syn::ReturnType::Type(_, pat_type) => pat_type.as_ref(),
            syn::ReturnType::Default => panic!("Expected a function return type"),
        }
    }
    #[allow(dead_code)]
    fn output_type_is(&self, ty: &str) -> bool {
        let output_type = self.output_type();
        match output_type {
            syn::Type::Path(type_path) => {
                let path = &type_path.path;
                let segments = &path.segments;
                let segment = segments.first().unwrap();
                let ident = &segment.ident;
                ident == ty
            }
            _ => false,
        }
    }
    #[allow(dead_code)]
    fn output_type_is_option(&self) -> bool {
        let output_type = self.output_type();
        if let syn::Type::Path(type_path) = output_type {
            let path = &type_path.path;
            let segments = &path.segments;
            let segment = segments.first().unwrap();
            let ident = &segment.ident;
            ident == "Option"
        } else {
            false
        }
    }
    #[allow(dead_code)]
    fn output_type_is_option_of(&self, ty: &str) -> bool {
        let output_type = self.output_type();
        if let syn::Type::Path(type_path) = output_type {
            let path = &type_path.path;
            let segments = &path.segments;
            let segment = segments.first().unwrap();
            let ident = &segment.ident;
            if ident == "Option" {
                if let syn::PathArguments::AngleBracketed(args) = &segment.arguments {
                    if let Some(syn::GenericArgument::Type(syn::Type::Path(inner_type_path))) =
                        args.args.first()
                    {
                        if let Some(inner_segment) = inner_type_path.path.segments.first() {
                            return inner_segment.ident == ty;
                        }
                    }
                }
            }
        }
        false
    }
}

/// Get options for init/destroy encode/decode and wit path
/// `init="guest_init"` : with fn `guest_init(buffer) -> Result<_, String>`
/// `destroy="guest_destroy"` : with `fn guest_destroy()`
/// `decode="decode_input"` : with `fn decode_input(&DataModel) -> #input_type`
/// `encode="encode_output"` : with `fn encode_output(DataModel, #output_type) -> DataModel`
/// `wit="path/to/graph/"` : with path to wit graph directory, default is `../../wit/graph` to sdk-wit.
#[allow(dead_code)]
fn get_options(
    args: &syn::AttributeArgs,
    _op: &OperatorInput,
) -> (
    Option<Ident>,
    Option<Ident>,
    Option<Ident>,
    Option<Ident>,
    String,
) {
    let mut init: Option<Ident> = None;
    let mut destroy: Option<Ident> = None;
    let mut encode: Option<Ident> = None;
    let mut decode: Option<Ident> = None;
    let mut path = get_default_wit_path();
    for arg in args {
        if let syn::NestedMeta::Meta(syn::Meta::NameValue(name_value)) = arg {
            if name_value.path.is_ident("init") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    init = Some(Ident::new(
                        &lit_str.value(),
                        proc_macro::Span::call_site().into(),
                    ));
                }
            }
            if name_value.path.is_ident("destroy") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    destroy = Some(Ident::new(
                        &lit_str.value(),
                        proc_macro::Span::call_site().into(),
                    ));
                }
            }
            if name_value.path.is_ident("encode") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    encode = Some(Ident::new(
                        &lit_str.value(),
                        proc_macro::Span::call_site().into(),
                    ));
                }
            }
            if name_value.path.is_ident("decode") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    decode = Some(Ident::new(
                        &lit_str.value(),
                        proc_macro::Span::call_site().into(),
                    ));
                }
            }
            if name_value.path.is_ident("wit") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    path = lit_str.value();
                }
            }
        }
    }
    (init, destroy, decode, encode, path)
}

/// Defines a map operator.
///
/// # Panics
/// Panics during macro expansion if encoding and decoding options are not supplied
/// together, or the function signature is unsupported.
#[proc_macro_attribute]
pub fn map_operator(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let args = parse_macro_input!(_attr as syn::AttributeArgs);
    let operator_input = parse_macro_input!(item as OperatorInput);
    let func = operator_input.func();
    let func_name = &operator_input.name();
    let use_defaults = use_defaults_2(&TokenStream::new());
    let impl_defaults = impl_defaults_2(&TokenStream::new());
    let (init_fn, _destroy_fn, decode_input, encode_output, wit_path) =
        get_options(&args, &operator_input);
    let process_code = if decode_input.is_none() && encode_output.is_none() {
        quote!(
            #func_name(input)
        )
    } else if decode_input.is_some() && encode_output.is_some() {
        if operator_input.output_type_is_option() {
            let decode_fn = decode_input.unwrap();
            let encode_fn = encode_output.unwrap();
            quote!(
                let user_input = #decode_fn(&input);
                let user_output = #func_name(user_input);
                match user_output {
                    Some(user_output) => #encode_fn(input, user_output),
                    None => Ok(input),
                }
            )
        } else {
            let decode_fn = decode_input.unwrap();
            let encode_fn = encode_output.unwrap();
            quote!(
                let user_input = #decode_fn(&input);
                let user_output = #func_name(user_input);
                #encode_fn(input, user_output)
            )
        }
    } else {
        panic!("Unsupported encode, decode or type settings");
    };

    let init_code = if init_fn.is_some() {
        quote!(#init_fn(configuration))
    } else {
        quote!(true)
    };

    let wit_path = syn::LitStr::new(&wit_path, proc_macro::Span::call_site().into());
    quote!(
        #func

        wit_bindgen::generate!({
            world: "map-impl",
            path: #wit_path,
        });
        #use_defaults
        #impl_defaults

        struct Module;

        impl exports::wasm_graph::processor::map::Guest for Module {
            fn process(input: DataModel) -> Result<DataModel, Error> {
                #process_code
            }

            fn init(configuration: ModuleConfiguration) -> bool {
                #init_code
            }
        }

        export!(Module);
    )
    .into()
}

/// Defines a filter operator.
///
/// # Panics
/// Panics during macro expansion if unsupported encoding or decoding options are supplied.
#[proc_macro_attribute]
pub fn filter_operator(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let args = parse_macro_input!(_attr as syn::AttributeArgs);
    let operator_input = parse_macro_input!(item as OperatorInput);
    let func = operator_input.func();
    let func_name = &operator_input.name();
    let use_defaults = use_defaults_2(&TokenStream::new());
    let impl_defaults = impl_defaults_2(&TokenStream::new());
    let (init_fn, _destroy_fn, decode_input, encode_output, wit_path) =
        get_options(&args, &operator_input);
    let process_code = if decode_input.is_none() && encode_output.is_none() {
        quote!(
            #func_name(input)
        )
    } else if decode_input.is_some() && encode_output.is_none() {
        let decode_fn = decode_input.unwrap();
        quote!(
            let user_input = #decode_fn(&input);
            #func_name(user_input)
        )
    } else {
        panic!("Unsupported encode, decode or type settings");
    };

    let init_code = if init_fn.is_some() {
        quote!(#init_fn(configuration))
    } else {
        quote!(true)
    };

    let wit_path = syn::LitStr::new(&wit_path, proc_macro::Span::call_site().into());
    quote!(

        #func

        wit_bindgen::generate!({
            world: "filter-impl",
            path: #wit_path,
        });
        #use_defaults
        #impl_defaults

        struct Module;

        impl exports::wasm_graph::processor::filter::Guest for Module {
            fn process(input: DataModel) -> Result<bool, Error> {
                #process_code
            }

            fn init(configuration: ModuleConfiguration) -> bool {
                #init_code
            }
        }

        export!(Module);

    )
    .into()
}

/// Defines a branch operator.
///
/// # Panics
/// Panics during macro expansion if unsupported encoding or decoding options are supplied.
#[proc_macro_attribute]
pub fn branch_operator(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let args = parse_macro_input!(_attr as syn::AttributeArgs);
    let operator_input = parse_macro_input!(item as OperatorInput);
    let func = operator_input.func();
    let func_name = &operator_input.name();
    let use_defaults = use_defaults_2(&TokenStream::new());
    let impl_defaults = impl_defaults_2(&TokenStream::new());
    let (init_fn, _destroy_fn, decode_input, encode_output, wit_path) =
        get_options(&args, &operator_input);

    let process_code = if decode_input.is_none() && encode_output.is_none() {
        quote!(
            #func_name(timestamp, input)
        )
    } else if decode_input.is_some() && encode_output.is_none() {
        let decode_fn = decode_input.unwrap();
        quote!(
            let user_input = #decode_fn(&input);
            #func_name(timestamp, user_input)
        )
    } else {
        panic!("Unsupported encode, decode or type settings");
    };

    let init_code = if init_fn.is_some() {
        quote!(#init_fn(configuration))
    } else {
        quote!(true)
    };

    let wit_path = syn::LitStr::new(&wit_path, proc_macro::Span::call_site().into());
    quote!(

        #func

        wit_bindgen::generate!({
            world: "branch-impl",
            path: #wit_path,
        });
        #use_defaults
        #impl_defaults

        struct Module;
        impl exports::wasm_graph::processor::branch::Guest for Module {
            fn process(timestamp: HybridLogicalClock, input: DataModel) -> Result<bool, Error> {
                #process_code
            }

            fn init(configuration: ModuleConfiguration) -> bool {
                #init_code
            }
        }
        export!(Module);

    )
    .into()
}

/// Defines an accumulate operator.
///
/// # Panics
/// Panics during macro expansion if encoding or decoding options are supplied.
#[proc_macro_attribute]
pub fn accumulate_operator(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let args = parse_macro_input!(_attr as syn::AttributeArgs);
    let operator_input = parse_macro_input!(item as OperatorInput);
    let func = operator_input.func();
    let func_name = &operator_input.name();
    let use_defaults = use_defaults_2(&TokenStream::new());
    let impl_defaults = impl_defaults_2(&TokenStream::new());
    let (init_fn, _destroy_fn, decode_input, encode_output, wit_path) =
        get_options(&args, &operator_input);
    let process_code = if decode_input.is_none() && encode_output.is_none() {
        quote!(
            #func_name(staged, input)
        )
    } else {
        panic!("Unsupported encode, decode or type settings");
    };

    let init_code = if init_fn.is_some() {
        quote!(#init_fn(configuration))
    } else {
        quote!(true)
    };

    let wit_path = syn::LitStr::new(&wit_path, proc_macro::Span::call_site().into());
    quote!(
        #func

        wit_bindgen::generate!({
            world: "accumulate-impl",
            path: #wit_path,
        });
        #use_defaults
        #impl_defaults

        struct Module;

        impl exports::wasm_graph::processor::accumulate::Guest for Module {
            fn process(staged: DataModel, input: Vec<DataModel>) -> Result<DataModel, Error> {
                #process_code
            }

            fn init(configuration: ModuleConfiguration) -> bool {
                #init_code
            }
        }

        export!(Module);

    )
    .into()
}

/// Defines a delay operator.
///
/// # Panics
/// Panics during macro expansion if encoding or decoding options are supplied.
#[proc_macro_attribute]
pub fn delay_operator(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let args = parse_macro_input!(_attr as syn::AttributeArgs);
    let operator_input = parse_macro_input!(item as OperatorInput);
    let func = operator_input.func();
    let func_name = &operator_input.name();
    let use_defaults = use_defaults_2(&TokenStream::new());
    let impl_defaults = impl_defaults_2(&TokenStream::new());
    let (init_fn, _destroy_fn, decode_input, encode_output, wit_path) =
        get_options(&args, &operator_input);
    let process_code = if decode_input.is_none() && encode_output.is_none() {
        quote!(
            #func_name(input, timestamp)
        )
    } else {
        panic!("Unsupported encode, decode or type settings");
    };

    let init_code = if init_fn.is_some() {
        quote!(#init_fn(configuration))
    } else {
        quote!(true)
    };

    let wit_path = syn::LitStr::new(&wit_path, proc_macro::Span::call_site().into());
    quote!(

        #func

        wit_bindgen::generate!({
            world: "delay-impl",
            path: #wit_path,
        });
        #use_defaults
        #impl_defaults

        struct Module;
        impl exports::wasm_graph::processor::delay::Guest for Module {
            fn process(input: DataModel, timestamp: HybridLogicalClock) -> Result<HybridLogicalClock, Error> {
                #process_code
            }

            fn init(configuration: ModuleConfiguration) -> bool {
                #init_code
            }
        }
        export!(Module);

    )
    .into()
}

/// Defines a trigger-delay operator.
///
/// # Panics
/// Panics during macro expansion if `reset` or `get_timeout_policy` is missing,
/// or encoding or decoding options are supplied.
#[proc_macro_attribute]
pub fn trigger_delay_operator(_attr: TokenStream, item: TokenStream) -> TokenStream {
    let args = parse_macro_input!(_attr as syn::AttributeArgs);
    let operator_input = parse_macro_input!(item as OperatorInput);
    let func = operator_input.func();
    let func_name = &operator_input.name();
    let use_defaults = use_defaults_2(&TokenStream::new());
    let impl_defaults = impl_defaults_2(&TokenStream::new());
    let (init_fn, _destroy_fn, decode_input, encode_output, wit_path) =
        get_options(&args, &operator_input);

    // Parse the required `reset` and `get_timeout_policy` attributes. They are
    // specific to trigger-delay so they live here rather than in `get_options`
    // (which would force every other operator's caller to ignore them).
    // Both panic at macro-expansion time if missing.
    let mut reset_fn: Option<Ident> = None;
    let mut get_timeout_policy_fn: Option<Ident> = None;
    for arg in &args {
        if let syn::NestedMeta::Meta(syn::Meta::NameValue(name_value)) = arg {
            if name_value.path.is_ident("reset") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    reset_fn = Some(Ident::new(
                        &lit_str.value(),
                        proc_macro::Span::call_site().into(),
                    ));
                }
            }
            if name_value.path.is_ident("get_timeout_policy") {
                if let syn::Lit::Str(lit_str) = &name_value.lit {
                    get_timeout_policy_fn = Some(Ident::new(
                        &lit_str.value(),
                        proc_macro::Span::call_site().into(),
                    ));
                }
            }
        }
    }

    let process_code = if decode_input.is_none() && encode_output.is_none() {
        quote!(
            #func_name(input)
        )
    } else {
        panic!("Unsupported encode, decode or type settings");
    };

    let init_code = if init_fn.is_some() {
        quote!(#init_fn(configuration))
    } else {
        quote!(true)
    };

    let reset_code = if let Some(ref r) = reset_fn {
        quote!(#r())
    } else {
        panic!("trigger_delay_operator requires a reset attribute, e.g. #[trigger_delay_operator(reset = \"my_reset_fn\", get_timeout_policy = \"my_get_timeout_policy_fn\")]");
    };

    let get_timeout_policy_code = if let Some(ref gtp) = get_timeout_policy_fn {
        quote!(#gtp())
    } else {
        panic!("trigger_delay_operator requires a get_timeout_policy attribute, e.g. #[trigger_delay_operator(reset = \"my_reset_fn\", get_timeout_policy = \"my_get_timeout_policy_fn\")]");
    };

    let wit_path = syn::LitStr::new(&wit_path, proc_macro::Span::call_site().into());
    quote!(

        #func

        wit_bindgen::generate!({
            world: "trigger-delay-impl",
            path: #wit_path,
        });
        #use_defaults
        #impl_defaults
        use exports::wasm_graph::processor::trigger_delay::{TimeoutPolicy, TriggerAction};

        struct Module;
        impl exports::wasm_graph::processor::trigger_delay::Guest for Module {
            fn process(input: DataModel) -> Result<TriggerAction, Error> {
                #process_code
            }

            fn reset() {
                #reset_code
            }

            fn get_timeout_policy() -> TimeoutPolicy {
                #get_timeout_policy_code
            }

            fn init(configuration: ModuleConfiguration) -> bool {
                #init_code
            }
        }
        export!(Module);

    )
    .into()
}

// struct MacroInputIdents {
//     idents: Vec<Ident>,
// }
// impl Parse for MacroInputIdents {
//     fn parse(input: ParseStream<'_>) -> Result<Self> {
//         let mut idents = Vec::new();
//         while !input.is_empty() {
//             let ident: Ident = input.parse()?;
//             idents.push(ident);
//             if input.peek(Token![,]) {
//                 let _comma: Token![,] = input.parse()?;
//             }
//         }
//         Ok(MacroInputIdents { idents })
//     }
// }

/// Include All use statements for Types by default.
/// - `use std::time::Duration;`
/// - `use wasm_graph::processor::types::*;`
/// - `use wasm_graph::processor::hybrid_logical_clock::HybridLogicalClock;`
fn use_defaults_2(_input: &TokenStream) -> TokenStream2 {
    quote!(
        use std::time::Duration;
        use wasm_graph::processor::types::*;
        use wasm_graph::processor::hybrid_logical_clock::HybridLogicalClock;
    )
}

/// Include All impl for Types by default.
fn impl_defaults_2(input: &TokenStream) -> TokenStream2 {
    let impl_bufferorbytes = impl_bufferorbytes_2(input);
    let impl_bufferorstring = impl_bufferorstring_to_string_2(input);
    let impl_hybrid_logical_clock = impl_timestamp_to_hybrid_logical_clock_2(input);
    let impl_timespec_to_duration: TokenStream2 = impl_timespec_to_duration_2(input);
    quote!(
        #impl_bufferorbytes
        #impl_bufferorstring
        #impl_hybrid_logical_clock
        #impl_timespec_to_duration
    )
}

/// Implement `Timespec` to/from `Duration` with function(s):
/// - `pub fn from(timespec: Timespec) -> Duration`.
/// - `pub fn from(duration: Duration) -> Timespec`.
#[proc_macro]
pub fn impl_timespec_to_duration(input: TokenStream) -> TokenStream {
    impl_timespec_to_duration_2(&input).into()
}
fn impl_timespec_to_duration_2(_input: &TokenStream) -> TokenStream2 {
    let output = quote!(
        impl From<Timespec> for Duration {
            fn from(timespec: Timespec) -> Self {
                Duration::new(timespec.secs as u64, timespec.nanos as u32)
            }
        }
        impl From<Duration> for Timespec {
            fn from(duration: Duration) -> Self {
                Timespec {
                    secs: duration.as_secs() as u64,
                    nanos: duration.subsec_nanos() as u32,
                }
            }
        }
    );
    output
}
/// Implement `Timestamp` to `HybridLogicalClock` with function(s):
/// - `pub fn from(timestamp: Timestamp) -> Self`.
#[proc_macro]
pub fn impl_timestamp_to_hybrid_logical_clock(input: TokenStream) -> TokenStream {
    impl_timestamp_to_hybrid_logical_clock_2(&input).into()
}
fn impl_timestamp_to_hybrid_logical_clock_2(_input: &TokenStream) -> TokenStream2 {
    let output = quote!(
        impl From<Timestamp> for HybridLogicalClock {
            fn from(timestamp: Timestamp) -> Self {
                HybridLogicalClock {
                    timestamp: timestamp.timestamp,
                    counter: timestamp.counter,
                    node_id: timestamp.node_id.into(),
                }
            }
        }
    );
    output
}
/// Implement `BufferOrString` to `String` with function(s):
/// - `pub fn from(buffer_or_string: BufferOrString) -> Self`.
#[proc_macro]
pub fn impl_bufferorstring_to_string(input: TokenStream) -> TokenStream {
    impl_bufferorstring_to_string_2(&input).into()
}
fn impl_bufferorstring_to_string_2(_input: &TokenStream) -> TokenStream2 {
    let output = quote!(
        impl From<BufferOrString> for String {
            fn from(buffer_or_string: BufferOrString) -> Self {
                match buffer_or_string {
                    BufferOrString::Buffer(buffer) => String::from_utf8(buffer.read()).unwrap(),
                    BufferOrString::String(string) => string,
                }
            }
        }
    );
    output
}
/// Implement `BufferOrBytes` with function(s):
/// - `pub fn read(&self) -> Vec<u8>`.
#[proc_macro]
pub fn impl_bufferorbytes(input: TokenStream) -> TokenStream {
    impl_bufferorbytes_2(&input).into()
}
fn impl_bufferorbytes_2(_input: &TokenStream) -> TokenStream2 {
    let fn_read = quote!(
        pub fn read(&self) -> Vec<u8> {
            match self {
                BufferOrBytes::Buffer(buffer) => buffer.read(),
                BufferOrBytes::Bytes(bytes) => bytes.clone(),
            }
        }
    );
    let output = quote!(
        impl BufferOrBytes {
            #fn_read
        }
    );
    output
}

/// Implement `HybridLogicalClock` with function(s):
/// - `pub fn new() -> Self`.
#[proc_macro]
pub fn impl_hybrid_logical_clock(input: TokenStream) -> TokenStream {
    impl_hybrid_logical_clock_2(&input).into()
}
fn impl_hybrid_logical_clock_2(_input: &TokenStream) -> TokenStream2 {
    let fn_new = quote!(
        pub fn new() -> Self {
            hybrid_logical_clock_default()
        }
    );
    let output = quote!(
        impl HybridLogicalClock {
            #fn_new
        }
    );
    output
}

// --------------------- Tests ---------------------
#[cfg(test)]
mod tests {

    use super::*;
    use serial_test::serial;

    #[test]
    #[serial]
    fn test_get_default_path() {
        let path = get_default_wit_path();
        assert_eq!(path, format!("{CARGO_MANIFEST_DIR}/graph"));
        // Store existing env path
        let existing_env = std::env::var("SDK_WIT_PATH");
        // Set new env path for test
        std::env::set_var("SDK_WIT_PATH", "/path/to/wit");
        let path = get_default_wit_path();
        assert_eq!(path, "/path/to/wit");
        // Reset the env path
        if let Ok(val) = existing_env {
            std::env::set_var("SDK_WIT_PATH", val);
        } else {
            std::env::remove_var("SDK_WIT_PATH");
        }
    }
    #[test]
    #[serial]
    fn test_default_wit_path() {
        let path = default_wit_path2().to_string();
        assert_eq!(path, format!("\"{CARGO_MANIFEST_DIR}/graph\""));
    }
    #[test]
    #[serial]
    fn test_wit_bindgen() {
        let input = "\"world_name\"".to_string();
        let output = wit_bindgen2(input.parse().unwrap()).to_string();
        let expected = format!(
            "wit_bindgen :: generate ! (\"world_name\" in \"{CARGO_MANIFEST_DIR}/graph\") ;"
        );
        assert_eq!(output, expected);
    }
    #[test]
    #[serial]
    fn test_wasmtime_bindgen() {
        let input = "\"world_name\"".to_string();
        let output = wasmtime_bindgen2(input.parse().unwrap()).to_string();
        let expected = format!(
            "wasmtime :: component :: bindgen ! (\"world_name\" in \"{CARGO_MANIFEST_DIR}/graph\") ;"
        );
        assert_eq!(output, expected);
    }
    #[test]
    #[serial]
    fn test_with_default_path_no_change_if_not_wit_bindgen_or_wasmtime_bindgen() {
        let input = "wasmtime :: component :: something_else ! (\"world_name\") ;";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        assert_eq!(output, input);
        let input = "something_else :: component :: generate ! (\"world_name\") ;";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        assert_eq!(output, input);
    }
    #[test]
    #[serial]
    fn test_with_default_path_wit_bindgen_no_group() {
        let input = "wit_bindgen::generate!(\"world_name\");";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!(
            "wit_bindgen :: generate ! (\"world_name\" in \"{CARGO_MANIFEST_DIR}/graph\") ;"
        );
        assert_eq!(output, expected);
    }
    #[test]
    #[serial]
    fn test_with_default_path_wasmtime_bindgen_no_group() {
        let input = "wasmtime::component::bindgen!(\"world_name\");";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!(
            "wasmtime :: component :: bindgen ! (\"world_name\" in \"{CARGO_MANIFEST_DIR}/graph\") ;"
        );
        assert_eq!(output, expected);
    }
    #[test]
    #[serial]
    fn test_with_default_path_wit_bindgen_group() {
        let input = "wit_bindgen::generate!({world: \"world_name\"});";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!(
            "wit_bindgen :: generate ! ({{ world : \"world_name\" , path : \"{CARGO_MANIFEST_DIR}/graph\" }}) ;"
        );
        assert_eq!(output, expected);

        let input = "wit_bindgen::generate!({world: \"world_name\", });";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!(
            "wit_bindgen :: generate ! ({{ world : \"world_name\" , path : \"{CARGO_MANIFEST_DIR}/graph\" }}) ;"
        );
        assert_eq!(output, expected);

        let input = "wit_bindgen::generate!({world: \"world_name\", with:{}});";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!(
            "wit_bindgen :: generate ! ({{ world : \"world_name\" , with : {{ }} , path : \"{CARGO_MANIFEST_DIR}/graph\" }}) ;"
        );
        assert_eq!(output, expected);
    }
    #[test]
    #[serial]
    fn test_with_default_path_wasmtime_bindgen_group() {
        let input = "wasmtime::component::bindgen!({world: \"world_name\"});";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!("wasmtime :: component :: bindgen ! ({{ world : \"world_name\" , path : \"{CARGO_MANIFEST_DIR}/graph\" }}) ;");
        assert_eq!(output, expected);

        let input = "wasmtime::component::bindgen!({world: \"world_name\", });";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!("wasmtime :: component :: bindgen ! ({{ world : \"world_name\" , path : \"{CARGO_MANIFEST_DIR}/graph\" }}) ;");
        assert_eq!(output, expected);

        let input = "wasmtime::component::bindgen!({world: \"world_name\", with:{}});";
        let output = with_default_path2(quote!(), input.parse().unwrap()).to_string();
        let expected = format!("wasmtime :: component :: bindgen ! ({{ world : \"world_name\" , with : {{ }} , path : \"{CARGO_MANIFEST_DIR}/graph\" }}) ;");
        assert_eq!(output, expected);
    }
}
