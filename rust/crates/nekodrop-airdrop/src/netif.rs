// SPDX-License-Identifier: GPL-2.0-only
//! Finding the AWDL adapter (awdl0) and its link-local address.
use std::net::{Ipv6Addr, SocketAddr, SocketAddrV6, UdpSocket};

/// The index of the adapter with this name (Windows: its alias, as shown).
#[cfg(windows)]
pub fn interface_index(alias: &str) -> Option<u32> {
    use windows::core::PCWSTR;
    use windows::Win32::NetworkManagement::IpHelper::{ConvertInterfaceAliasToLuid, ConvertInterfaceLuidToIndex};
    use windows::Win32::NetworkManagement::Ndis::NET_LUID_LH;
    let wide: Vec<u16> = alias.encode_utf16().chain(Some(0)).collect();
    let mut luid = NET_LUID_LH::default();
    let mut index = 0u32;
    unsafe {
        if ConvertInterfaceAliasToLuid(PCWSTR(wide.as_ptr()), &mut luid).is_err() {
            return None;
        }
        if ConvertInterfaceLuidToIndex(&luid, &mut index).is_err() {
            return None;
        }
    }
    (index != 0).then_some(index)
}

#[cfg(unix)]
pub fn interface_index(alias: &str) -> Option<u32> {
    let c = std::ffi::CString::new(alias).ok()?;
    let i = unsafe { libc::if_nametoindex(c.as_ptr()) };
    (i != 0).then_some(i)
}

/// The address the system sends from on this interface. Connecting a datagram
/// socket picks the source address and sends nothing.
pub fn link_local_address(index: u32) -> Option<Ipv6Addr> {
    let s = UdpSocket::bind(SocketAddr::from((Ipv6Addr::UNSPECIFIED, 0))).ok()?;
    s.connect(SocketAddrV6::new(crate::mdns::GROUP, crate::mdns::PORT, 0, index)).ok()?;
    match s.local_addr().ok()? {
        SocketAddr::V6(a) if !a.ip().is_unspecified() => Some(*a.ip()),
        _ => None,
    }
}
