// SPDX-License-Identifier: GPL-2.0-only
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <cfgmgr32.h>
#include <setupapi.h>
#include <winioctl.h>

#include <cstring>
#include <cwchar>
#include <limits>
#include <string>
#include <vector>

#include "proxy.h"
#include "regproxy_ioctl.h"

namespace {

uint16_t id_field(const wchar_t *instance, const wchar_t *key) {
  const size_t key_len = std::wcslen(key);
  for (const wchar_t *at = instance; *at != L'\0'; ++at) {
    if (_wcsnicmp(at, key, key_len) != 0) continue;
    wchar_t *end = nullptr;
    const unsigned long value = std::wcstoul(at + key_len, &end, 16);
    if (end != at + key_len) return static_cast<uint16_t>(value);
  }
  return 0;
}

uint32_t parse_subsystem_id(const wchar_t *instance) {
  constexpr auto hex_digits = L"0123456789ABCDEFabcdef";
  for (const wchar_t *at = instance; *at != L'\0'; ++at) {
    if (_wcsnicmp(at, L"SUBSYS_", 7) != 0) continue;
    const wchar_t *digits = at + 7;
    if (std::wcsspn(digits, hex_digits) != 8) continue;
    if (digits[8] && digits[8] != L'&' && digits[8] != L'\\') continue;
    return static_cast<uint32_t>(std::wcstoul(digits, nullptr, 16));
  }
  return 0;
}

std::string hex4(uint16_t v) {
  char buf[8];
  std::snprintf(buf, sizeof(buf), "%04X", static_cast<unsigned>(v));
  return buf;
}

} // namespace

RegProxy::~RegProxy() { close(); }

void RegProxy::close() {
  if (!_handle) return;
  if (!CloseHandle(reinterpret_cast<HANDLE>(_handle))) _failed = true;
  _handle = nullptr;
}

bool RegProxy::open(std::string &error, uint16_t expect_vendor, uint16_t expect_device) {
  close();
  _vendor = 0;
  _device = 0;
  _subsystem = 0;
  _subsystem_vendor = 0;
  _bar_len = 0;
  _failed = false;
  error.clear();

  const GUID *iface = &GUID_DEVINTERFACE_WINAWDL_REGPROXY;
  HDEVINFO set = SetupDiGetClassDevsW(iface, nullptr, nullptr,
                                      DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
  if (set == INVALID_HANDLE_VALUE) {
    error = "register-proxy interface enumeration failed (error " +
            std::to_string(GetLastError()) + ")";
    _failed = true;
    return false;
  }

  HANDLE handle = INVALID_HANDLE_VALUE;
  DWORD open_error = ERROR_FILE_NOT_FOUND;
  bool matched = false;
  for (DWORD index = 0;; ++index) {
    SP_DEVICE_INTERFACE_DATA data{};
    data.cbSize = sizeof(data);
    if (!SetupDiEnumDeviceInterfaces(set, nullptr, iface, index, &data)) {
      const DWORD enum_err = GetLastError();
      if (enum_err != ERROR_NO_MORE_ITEMS && open_error == ERROR_FILE_NOT_FOUND)
        open_error = enum_err;
      break;
    }

    DWORD size = 0;
    SetupDiGetDeviceInterfaceDetailW(set, &data, nullptr, 0, &size, nullptr);
    if (size < sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W)) continue;

    std::vector<uint8_t> storage(size);
    auto *detail = reinterpret_cast<SP_DEVICE_INTERFACE_DETAIL_DATA_W *>(storage.data());
    detail->cbSize = sizeof(*detail);
    SP_DEVINFO_DATA devinfo{};
    devinfo.cbSize = sizeof(devinfo);
    wchar_t instance[MAX_DEVICE_ID_LEN] = {};
    if (!SetupDiGetDeviceInterfaceDetailW(set, &data, detail, size, nullptr, &devinfo) ||
        !SetupDiGetDeviceInstanceIdW(set, &devinfo, instance, MAX_DEVICE_ID_LEN, nullptr)) {
      open_error = GetLastError();
      continue;
    }

    const uint16_t vendor = id_field(instance, L"VEN_");
    const uint16_t device = id_field(instance, L"DEV_");
    if (expect_vendor != 0 && vendor != expect_vendor) continue;
    if (expect_device != 0 && device != expect_device) continue;
    matched = true;

    HANDLE cand = CreateFileW(detail->DevicePath, GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                              OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (cand == INVALID_HANDLE_VALUE) {
      open_error = GetLastError();
      continue;
    }

    REGPROXY_INFO info{};
    DWORD returned = 0;
    if (!DeviceIoControl(cand, IOCTL_REGPROXY_GET_INFO, nullptr, 0, &info, sizeof(info),
                         &returned, nullptr)) {
      open_error = GetLastError();
      CloseHandle(cand);
      continue;
    }
    if (returned < sizeof(info)) {
      open_error = ERROR_INSUFFICIENT_BUFFER;
      CloseHandle(cand);
      continue;
    }
    if (info.version != REGPROXY_VERSION) {
      open_error = ERROR_REVISION_MISMATCH;
      CloseHandle(cand);
      continue;
    }

    const uint32_t subsys = parse_subsystem_id(instance);
    _vendor = vendor;
    _device = device;
    _subsystem = static_cast<uint16_t>(subsys >> 16);
    _subsystem_vendor = static_cast<uint16_t>(subsys & 0xffffu);
    _bar_len = info.bar_len;
    handle = cand;
    break;
  }
  SetupDiDestroyDeviceInfoList(set);

  if (handle == INVALID_HANDLE_VALUE) {
    _failed = true;
    if (!matched && (expect_vendor != 0 || expect_device != 0)) {
      error = "no register-proxy interface for PCI " + hex4(expect_vendor) + ":" + hex4(expect_device);
    } else {
      error = "register proxy not openable (error " + std::to_string(open_error) +
              "): is the driver bound to the card, the process elevated, and no other radio running?";
    }
    return false;
  }

  _handle = handle;
  return true;
}

bool RegProxy::batch_raw(std::span<REGPROXY_OP> ops) {
  if (!_handle) {
    _failed = true;
    SetLastError(ERROR_INVALID_HANDLE);
    return false;
  }
  if (ops.empty() || ops.size() > REGPROXY_MAX_OPS ||
      ops.size_bytes() > (std::numeric_limits<DWORD>::max)()) {
    _failed = true;
    SetLastError(ERROR_INVALID_PARAMETER);
    return false;
  }
  const DWORD bytes = static_cast<DWORD>(ops.size_bytes());
  DWORD returned = 0;
  if (!DeviceIoControl(reinterpret_cast<HANDLE>(_handle), IOCTL_REGPROXY_BATCH,
                       ops.data(), bytes, ops.data(), bytes, &returned, nullptr)) {
    _failed = true;
    return false;
  }
  if (returned != bytes) {
    _failed = true;
    SetLastError(ERROR_BAD_LENGTH);
    return false;
  }
  return true;
}

bool RegProxy::batch(std::vector<RegOp> &ops) {
  if (!_handle || ops.empty()) return false;
  const size_t bytes_sz = ops.size() * sizeof(REGPROXY_OP);
  _wire.resize(bytes_sz);
  auto *wire = reinterpret_cast<REGPROXY_OP *>(_wire.data());
  for (size_t i = 0; i < ops.size(); i++) {
    wire[i].offset = ops[i].offset;
    wire[i].value = ops[i].value;
    wire[i].width = 4;
    wire[i].kind = ops[i].kind;
    wire[i].reserved = 0;
  }
  if (!batch_raw(std::span<REGPROXY_OP>(wire, ops.size()))) return false;
  for (size_t i = 0; i < ops.size(); i++) ops[i].value = wire[i].value;
  return true;
}

bool RegProxy::one(uint32_t off, uint32_t value, uint8_t width, uint8_t kind,
                   uint32_t *read_value) {
  REGPROXY_OP op{};
  op.offset = off;
  op.value = value;
  op.width = width;
  op.kind = kind;
  if (!batch_raw(std::span<REGPROXY_OP>(&op, 1))) return false;
  if (read_value) *read_value = op.value;
  return true;
}

uint8_t RegProxy::read8(uint32_t off) {
  uint32_t v = UINT8_MAX;
  one(off, 0, 1, REGPROXY_READ, &v);
  return static_cast<uint8_t>(v);
}

uint16_t RegProxy::read16(uint32_t off) {
  uint32_t v = UINT16_MAX;
  one(off, 0, 2, REGPROXY_READ, &v);
  return static_cast<uint16_t>(v);
}

uint32_t RegProxy::read32(uint32_t off) {
  uint32_t v = UINT32_MAX;
  one(off, 0, 4, REGPROXY_READ, &v);
  return v;
}

bool RegProxy::write8(uint32_t off, uint8_t value) { return one(off, value, 1, REGPROXY_WRITE, nullptr); }
bool RegProxy::write16(uint32_t off, uint16_t value) { return one(off, value, 2, REGPROXY_WRITE, nullptr); }
bool RegProxy::write32(uint32_t off, uint32_t value) { return one(off, value, 4, REGPROXY_WRITE, nullptr); }
bool RegProxy::set8(uint32_t off, uint8_t bits) { return one(off, bits, 1, REGPROXY_SET_BITS, nullptr); }
bool RegProxy::set16(uint32_t off, uint16_t bits) { return one(off, bits, 2, REGPROXY_SET_BITS, nullptr); }
bool RegProxy::set32(uint32_t off, uint32_t bits) { return one(off, bits, 4, REGPROXY_SET_BITS, nullptr); }
bool RegProxy::clear8(uint32_t off, uint8_t bits) { return one(off, bits, 1, REGPROXY_CLEAR_BITS, nullptr); }
bool RegProxy::clear16(uint32_t off, uint16_t bits) { return one(off, bits, 2, REGPROXY_CLEAR_BITS, nullptr); }
bool RegProxy::clear32(uint32_t off, uint32_t bits) { return one(off, bits, 4, REGPROXY_CLEAR_BITS, nullptr); }
void RegProxy::set_bits(uint32_t off, uint32_t bits) { (void)set32(off, bits); }
void RegProxy::clear_bits(uint32_t off, uint32_t bits) { (void)clear32(off, bits); }

bool RegProxy::set_close_ops_raw(std::span<const REGPROXY_OP> ops) {
  if (!_handle || ops.size() > REGPROXY_MAX_CLOSE_OPS ||
      ops.size_bytes() > (std::numeric_limits<DWORD>::max)()) {
    _failed = true;
    return false;
  }
  const size_t nbytes = ops.size_bytes();
  _close_wire.resize(nbytes);
  if (nbytes > 0) std::memcpy(_close_wire.data(), ops.data(), nbytes);
  DWORD returned = 0;
  if (!DeviceIoControl(reinterpret_cast<HANDLE>(_handle), IOCTL_REGPROXY_SET_CLOSE_OPS,
                       nbytes > 0 ? _close_wire.data() : nullptr,
                       static_cast<DWORD>(nbytes), nullptr, 0, &returned, nullptr)) {
    _failed = true;
    return false;
  }
  return true;
}

bool RegProxy::set_close_ops(const std::vector<RegOp> &ops) {
  std::vector<REGPROXY_OP> wire(ops.size());
  for (size_t i = 0; i < ops.size(); i++) {
    wire[i].offset = ops[i].offset;
    wire[i].value = ops[i].value;
    wire[i].width = 4;
    wire[i].kind = ops[i].kind;
    wire[i].reserved = 0;
  }
  return set_close_ops_raw(std::span<const REGPROXY_OP>(wire.data(), wire.size()));
}

bool RegProxy::reopen(unsigned timeout_ms) {
  const uint16_t vendor = _vendor, device = _device;
  const uint32_t subsystem = subsystem_id();
  const std::vector<uint8_t> saved_close = _close_wire;
  close();
  const uint64_t end = GetTickCount64() + timeout_ms;
  for (;;) {
    std::string error;
    if (open(error, vendor, device)) {
      _failed = false;
      if (_vendor == vendor && _device == device && subsystem_id() == subsystem) {
        const auto *ops = reinterpret_cast<const REGPROXY_OP *>(saved_close.data());
        const size_t count = saved_close.size() / sizeof(REGPROXY_OP);
        if (set_close_ops_raw(std::span<const REGPROXY_OP>(ops, count))) return true;
      }
      close();
    }
    if (GetTickCount64() >= end) break;
    Sleep(50);
  }
  _failed = true;
  return false;
}
