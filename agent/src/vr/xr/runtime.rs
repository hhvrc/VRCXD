//! Finds the OpenXR runtime this PC has set active and opens it, as the OpenXR loader does
//! (`RuntimeManifestFile` in OpenXR-SDK-Source's `manifest_file.cpp`). Done here because the loader
//! is not installed on every PC that has a runtime, and because the loader would also load the API
//! layers meant for games. Nothing here chooses, changes or starts a runtime.

use std::ffi::{CString, OsStr};
use std::os::unix::ffi::OsStrExt;
use std::path::{Path, PathBuf};

use openxr as xr;
use xr::sys;

/// Where the active runtime's manifest may be, the first that exists wins: `$XR_RUNTIME_JSON` alone
/// when it is set, else the user's config folder and then the system's. The name with the
/// architecture in it goes before the plain one in each folder.
fn manifest_candidates(env: impl Fn(&str) -> Option<String>) -> Vec<PathBuf> {
    let env = |name: &str| env(name).filter(|v| !v.is_empty());
    if let Some(path) = env("XR_RUNTIME_JSON") {
        return vec![path.into()];
    }
    let user = env("XDG_CONFIG_HOME").map(PathBuf::from).or_else(|| env("HOME").map(|h| Path::new(&h).join(".config")));
    let system = env("XDG_CONFIG_DIRS").unwrap_or_else(|| "/etc/xdg".into());
    user.into_iter()
        .chain(system.split(':').filter(|d| !d.is_empty()).map(PathBuf::from))
        .chain([PathBuf::from("/etc")])
        .flat_map(|dir| {
            let dir = dir.join("openxr/1");
            [dir.join(format!("active_runtime.{}.json", std::env::consts::ARCH)), dir.join("active_runtime.json")]
        })
        .collect()
}

/// The library a manifest names: absolute, beside the manifest when it is a relative path (beside
/// the file a link leads to: runtimes link `active_runtime.json` to their own), or a bare name for
/// the system's library search.
fn library_path(manifest: &Path) -> Result<PathBuf, String> {
    let at = |e: String| format!("{}: {e}", manifest.display());
    let text = std::fs::read(manifest).map_err(|e| at(e.to_string()))?;
    let json: serde_json::Value = serde_json::from_slice(&text).map_err(|e| at(e.to_string()))?;
    let library = json["runtime"]["library_path"].as_str().ok_or_else(|| at("names no library".into()))?;
    if !library.contains('/') {
        return Ok(library.into());
    }
    let real = manifest.canonicalize().map_err(|e| at(e.to_string()))?;
    Ok(real.parent().unwrap_or(Path::new("/")).join(library))
}

/// The active runtime's entry points. Its library stays loaded: runtimes keep threads of their own.
pub fn open() -> Result<xr::Entry, String> {
    let manifest = manifest_candidates(|name| std::env::var(name).ok())
        .into_iter()
        .find(|p| p.is_file())
        .ok_or("no OpenXR runtime is set active on this PC")?;
    let library = library_path(&manifest)?;
    let name = CString::new(library.as_os_str().as_bytes()).map_err(|e| e.to_string())?;
    // SAFETY: a NUL-terminated name. The library is the one the user's system runs every OpenXR
    // program with.
    let module = unsafe { libc::dlopen(name.as_ptr(), libc::RTLD_NOW | libc::RTLD_LOCAL) };
    if module.is_null() {
        return Err(format!("the OpenXR runtime {} would not load: {}", library.display(), dl_error()));
    }
    // SAFETY: an open library and a NUL-terminated name.
    let negotiate = unsafe { libc::dlsym(module, c"xrNegotiateLoaderRuntimeInterface".as_ptr()) };
    if negotiate.is_null() {
        return Err(format!("{} is not an OpenXR runtime", library.display()));
    }
    // SAFETY: the function every runtime exports under this name has this type.
    let negotiate =
        unsafe { std::mem::transmute::<*mut libc::c_void, sys::pfn::NegotiateLoaderRuntimeInterface>(negotiate) };
    // SAFETY: what `negotiate` gave back is the runtime's own xrGetInstanceProcAddr.
    unsafe { xr::Entry::from_get_instance_proc_addr(negotiated(negotiate)?, &()) }
        .map_err(|e| format!("the OpenXR runtime {} has no entry points: {e}", library.display()))
}

fn dl_error() -> String {
    // SAFETY: dlerror gives a NUL-terminated string that lasts until this thread's next dl call.
    let error = unsafe { libc::dlerror() };
    if error.is_null() {
        return String::new();
    }
    // SAFETY: as above, and checked not to be null.
    OsStr::from_bytes(unsafe { std::ffi::CStr::from_ptr(error) }.to_bytes()).to_string_lossy().into_owned()
}

/// The loader's half of the handshake.
fn negotiated(negotiate: sys::pfn::NegotiateLoaderRuntimeInterface) -> Result<sys::pfn::GetInstanceProcAddr, String> {
    let info = sys::NegotiateLoaderInfo {
        struct_type: sys::NegotiateLoaderInfo::TYPE,
        struct_version: sys::NegotiateLoaderInfo::VERSION,
        struct_size: size_of::<sys::NegotiateLoaderInfo>(),
        min_interface_version: 1,
        max_interface_version: 1,
        min_api_version: xr::Version::new(1, 0, 0),
        max_api_version: xr::Version::new(1, 0x3ff, 0xfff),
    };
    let mut request = sys::NegotiateRuntimeRequest {
        struct_type: sys::NegotiateRuntimeRequest::TYPE,
        struct_version: sys::NegotiateRuntimeRequest::VERSION,
        struct_size: size_of::<sys::NegotiateRuntimeRequest>(),
        runtime_interface_version: 0,
        runtime_api_version: xr::Version::new(0, 0, 0),
        get_instance_proc_addr: None,
    };
    // SAFETY: both structs are filled in as the loader interface asks and outlive the call.
    let result = unsafe { negotiate(&info, &mut request) };
    if result != sys::Result::SUCCESS {
        return Err(format!("the OpenXR runtime refused the loader interface: {result}"));
    }
    request.get_instance_proc_addr.ok_or_else(|| "the OpenXR runtime gave no entry points".into())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn candidates(vars: &[(&str, &str)]) -> Vec<String> {
        manifest_candidates(|name| vars.iter().find(|(n, _)| *n == name).map(|(_, v)| (*v).to_owned()))
            .into_iter()
            .map(|p| p.display().to_string())
            .collect()
    }

    #[test]
    fn upstream_1545_the_active_runtime_is_looked_for_where_the_openxr_loader_looks() {
        assert_eq!(
            candidates(&[("XR_RUNTIME_JSON", "/x/rt.json"), ("HOME", "/home/a")]),
            ["/x/rt.json"],
            "the override stands alone"
        );
        let arch = std::env::consts::ARCH;
        assert_eq!(
            candidates(&[("HOME", "/home/a"), ("XR_RUNTIME_JSON", ""), ("XDG_CONFIG_DIRS", "/one:/two")]),
            ["/home/a/.config", "/one", "/two", "/etc"]
                .iter()
                .flat_map(|d| [
                    format!("{d}/openxr/1/active_runtime.{arch}.json"),
                    format!("{d}/openxr/1/active_runtime.json")
                ])
                .collect::<Vec<_>>()
        );
        assert!(candidates(&[("XDG_CONFIG_HOME", "/c"), ("HOME", "/h")])[1].starts_with("/c/openxr/1/"));
    }

    // WiVRn links active_runtime.json to its own manifest, whose library is beside that one.
    #[test]
    fn upstream_1545_a_relative_library_is_found_beside_the_manifest_a_link_leads_to() {
        let dir = tempfile::tempdir().unwrap();
        let root = dir.path().canonicalize().unwrap();
        let (share, config) = (root.join("share"), root.join("config"));
        std::fs::create_dir_all(&share).unwrap();
        std::fs::create_dir_all(&config).unwrap();
        let write = |library: &str| {
            std::fs::write(share.join("rt.json"), format!(r#"{{"runtime":{{"library_path":"{library}"}}}}"#)).unwrap();
        };
        let active = config.join("active_runtime.json");
        std::os::unix::fs::symlink(share.join("rt.json"), &active).unwrap();
        write("./librt.so");
        assert_eq!(library_path(&active), Ok(share.join("librt.so")));
        write("/usr/lib/librt.so");
        assert_eq!(library_path(&active), Ok("/usr/lib/librt.so".into()));
        write("librt.so");
        assert_eq!(library_path(&active), Ok("librt.so".into()));
        std::fs::write(share.join("rt.json"), "{}").unwrap();
        assert!(library_path(&active).unwrap_err().contains("names no library"));
    }

    #[test]
    fn upstream_1545_a_runtime_that_refuses_the_handshake_is_an_error() {
        unsafe extern "system" fn refuses(
            _: *const sys::NegotiateLoaderInfo,
            _: *mut sys::NegotiateRuntimeRequest,
        ) -> sys::Result {
            sys::Result::ERROR_INITIALIZATION_FAILED
        }
        unsafe extern "system" fn gives_nothing(
            info: *const sys::NegotiateLoaderInfo,
            _: *mut sys::NegotiateRuntimeRequest,
        ) -> sys::Result {
            assert_eq!(unsafe { (*info).struct_size }, size_of::<sys::NegotiateLoaderInfo>());
            sys::Result::SUCCESS
        }
        assert!(negotiated(refuses).is_err());
        assert!(negotiated(gives_nothing).is_err());
    }
}
