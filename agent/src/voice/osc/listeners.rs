//! The loopback TCP ports the running VRChat listens on, as the system's own socket table gives them.

use std::net::Ipv4Addr;

/// Whether a connection to 127.0.0.1 reaches a socket bound to this address.
fn takes_loopback(address: Ipv4Addr) -> bool {
    address == Ipv4Addr::LOCALHOST || address == Ipv4Addr::UNSPECIFIED
}

/// The ports the process accepts loopback connections on. The table names each socket's owner, so the
/// anti-cheat protected game is never opened for it.
#[cfg(windows)]
pub fn listening_ports(pid: u32) -> std::io::Result<Vec<u16>> {
    use std::ffi::c_void;

    use windows_sys::Win32::Foundation::{ERROR_INSUFFICIENT_BUFFER, NO_ERROR};

    // Declared here because the agent's windows-sys is built without its IpHelper feature.
    #[link(name = "iphlpapi")]
    unsafe extern "system" {
        fn GetExtendedTcpTable(
            table: *mut c_void,
            size: *mut u32,
            order: i32,
            family: u32,
            class: i32,
            reserved: u32,
        ) -> u32;
    }
    const AF_INET: u32 = 2;
    const TCP_TABLE_OWNER_PID_LISTENER: i32 = 3;
    /// MIB_TCPROW_OWNER_PID: state, local address and port, remote address and port, owner.
    const ROW: usize = 6;

    let mut table: Vec<u32> = Vec::new();
    // The table can grow between the call that sizes it and the one that fills it.
    for _ in 0..8 {
        let mut size = u32::try_from(table.len() * size_of::<u32>()).unwrap_or(u32::MAX);
        // SAFETY: the buffer holds `size` bytes, aligned for the DWORDs the table is made of.
        let status = unsafe {
            GetExtendedTcpTable(table.as_mut_ptr().cast(), &mut size, 0, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0)
        };
        match status {
            NO_ERROR => {
                let Some((&count, rows)) = table.split_first() else { return Ok(Vec::new()) };
                return Ok(rows
                    .as_chunks::<ROW>()
                    .0
                    .iter()
                    .take(count as usize)
                    .filter(|row| row[5] == pid && takes_loopback(row[1].to_ne_bytes().into()))
                    // The port is in network order in the low half.
                    .map(|row| u16::from_be(row[2] as u16))
                    .collect());
            }
            ERROR_INSUFFICIENT_BUFFER => table.resize((size as usize).div_ceil(size_of::<u32>()) + 16 * ROW, 0),
            error => return Err(std::io::Error::from_raw_os_error(error as i32)),
        }
    }
    Err(std::io::Error::other("the TCP table kept growing"))
}

/// The ports the game accepts loopback connections on. Under Proton its sockets belong to the
/// wineserver, so those of every wineserver count too; what answers is asked whether it is VRChat.
#[cfg(not(windows))]
pub fn listening_ports(pid: u32) -> std::io::Result<Vec<u16>> {
    let table = std::fs::read_to_string(format!("/proc/{pid}/net/tcp"))?;
    let sockets: std::collections::HashSet<String> = std::iter::once(pid)
        .chain(crate::platform::processes_named("wineserver"))
        .filter_map(|owner| std::fs::read_dir(format!("/proc/{owner}/fd")).ok())
        .flatten()
        .filter_map(|fd| {
            let link = std::fs::read_link(fd.ok()?.path()).ok()?;
            Some(link.to_str()?.strip_prefix("socket:[")?.strip_suffix(']')?.to_owned())
        })
        .collect();
    Ok(parse_proc(&table).into_iter().filter(|(_, inode)| sockets.contains(inode)).map(|(port, _)| port).collect())
}

/// The port and inode of each socket in `/proc/net/tcp` that takes loopback connections.
#[cfg(any(not(windows), test))]
fn parse_proc(table: &str) -> Vec<(u16, String)> {
    const LISTEN: &str = "0A";
    table
        .lines()
        .skip(1)
        .filter_map(|line| {
            let columns: Vec<&str> = line.split_whitespace().collect();
            let (address, port) = columns.get(1)?.split_once(':')?;
            // The kernel prints the network order address as one native number.
            let address = Ipv4Addr::from(u32::from_str_radix(address, 16).ok()?.to_ne_bytes());
            (*columns.get(3)? == LISTEN && takes_loopback(address))
                .then_some((u16::from_str_radix(port, 16).ok()?, (*columns.get(9)?).to_owned()))
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_process_own_loopback_listener_is_found() {
        let listener = std::net::TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let port = listener.local_addr().unwrap().port();
        assert!(listening_ports(std::process::id()).unwrap().contains(&port));
        #[cfg(windows)]
        assert!(!listening_ports(0).unwrap().contains(&port));
    }

    #[cfg(target_endian = "little")]
    #[test]
    fn only_loopback_listeners_are_read_from_proc() {
        let table = "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode\n\
            0: 0100007F:F6A0 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 111 1 0\n\
            1: 00000000:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 222 1 0\n\
            2: 0100007F:F6A0 0100007F:9C40 01 00000000:00000000 00:00000000 00000000  1000        0 333 1 0\n\
            3: 0501A8C0:0050 00000000:0000 0A 00000000:00000000 00:00000000 00000000  1000        0 444 1 0\n";
        assert_eq!(parse_proc(table), [(63136, "111".to_owned()), (8080, "222".to_owned())]);
    }
}
