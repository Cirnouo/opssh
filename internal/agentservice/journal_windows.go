package agentservice

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

const (
	recordPath     = `SOFTWARE\opssh-agent-transaction`
	recordName     = "State"
	recordSecurity = "O:BAG:BAD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;AU)"
)

var (
	registryDLL = windows.NewLazySystemDLL("advapi32.dll")
	createKey   = registryDLL.NewProc("RegCreateKeyExW")
	flushKey    = registryDLL.NewProc("RegFlushKey")
)

type machineJournal struct{ key registry.Key }

func acquireGuard() (windows.Handle, error) {
	sd, err := windows.SecurityDescriptorFromString("D:P(A;;GA;;;BA)(A;;GA;;;SY)")
	if err != nil {
		return 0, err
	}
	attr := windows.SecurityAttributes{Length: uint32(unsafe.Sizeof(windows.SecurityAttributes{})), SecurityDescriptor: sd}
	name, _ := windows.UTF16PtrFromString(`Global\opssh-agent-service-transaction-v1`)
	h, err := windows.CreateMutexEx(&attr, name, 0, windows.SYNCHRONIZE)
	if err != nil {
		if h != 0 {
			_ = windows.CloseHandle(h)
		}
		return 0, err
	}
	// The first live handle owns admission. Process termination releases the
	// name; the independent HKLM record still determines recovery.
	return h, nil
}

func openJournal(access uint32, create bool) (*machineJournal, error) {
	name, _ := windows.UTF16PtrFromString(recordPath)
	access |= registry.READ | registry.WOW64_64KEY
	const openLink = 8
	var h windows.Handle
	open := func() error {
		return windows.RegOpenKeyEx(windows.Handle(registry.LOCAL_MACHINE), name, openLink, access, &h)
	}
	err := open()
	if errors.Is(err, windows.ERROR_FILE_NOT_FOUND) && create {
		sd, err := windows.SecurityDescriptorFromString(recordSecurity)
		if err != nil {
			return nil, err
		}
		attr := windows.SecurityAttributes{Length: uint32(unsafe.Sizeof(windows.SecurityAttributes{})), SecurityDescriptor: sd}
		var created windows.Handle
		var disposition uint32
		code, _, _ := createKey.Call(uintptr(registry.LOCAL_MACHINE), uintptr(unsafe.Pointer(name)), 0, 0, 0, uintptr(access),
			uintptr(unsafe.Pointer(&attr)), uintptr(unsafe.Pointer(&created)), uintptr(unsafe.Pointer(&disposition)))
		if code != 0 {
			return nil, windows.Errno(code)
		}
		_ = windows.RegCloseKey(created)
		// Re-open the leaf itself even in a create race. Never follow an
		// existing registry symbolic link into another protected key.
		if err = open(); err != nil {
			return nil, err
		}
	} else if err != nil {
		return nil, err
	}
	k := registry.Key(h)
	if _, _, err := k.GetValue("SymbolicLinkValue", nil); !errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
		_ = k.Close()
		return nil, errJournal
	}
	if !protectedKey(h) {
		_ = k.Close()
		return nil, errJournal
	}
	return &machineJournal{k}, nil
}

// A missing key or value is empty state. Every existing leaf must pass the
// same link, owner, DACL, type, length and payload checks as a mutation.
func readReceipt() (*record, error) {
	j, err := openJournal(0, false)
	if errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
		return nil, nil
	}
	if err != nil {
		return nil, errJournal
	}
	defer j.key.Close()
	return j.read()
}

func protectedKey(h windows.Handle) bool {
	sd, err := windows.GetSecurityInfo(h, windows.SE_REGISTRY_KEY, windows.OWNER_SECURITY_INFORMATION|windows.DACL_SECURITY_INFORMATION)
	return err == nil && validDescriptor(sd)
}

func validDescriptor(sd *windows.SECURITY_DESCRIPTOR) bool {
	owner, _, err := sd.Owner()
	if err != nil || owner == nil || !(owner.IsWellKnown(windows.WinBuiltinAdministratorsSid) || owner.IsWellKnown(windows.WinLocalSystemSid)) {
		return false
	}
	control, _, err := sd.Control()
	if err != nil || control&windows.SE_DACL_PROTECTED == 0 {
		return false
	}
	dacl, _, err := sd.DACL()
	if err != nil || dacl == nil || dacl.AceCount != 3 {
		return false
	}
	seen := map[windows.WELL_KNOWN_SID_TYPE]bool{}
	for i := uint16(0); i < dacl.AceCount; i++ {
		var ace *windows.ACCESS_ALLOWED_ACE
		if windows.GetAce(dacl, uint32(i), &ace) != nil || ace == nil || ace.Header.AceType != windows.ACCESS_ALLOWED_ACE_TYPE || ace.Header.AceFlags != 0 {
			return false
		}
		sid := (*windows.SID)(unsafe.Pointer(&ace.SidStart))
		switch {
		case sid.IsWellKnown(windows.WinBuiltinAdministratorsSid) && ace.Mask == registry.ALL_ACCESS:
			seen[windows.WinBuiltinAdministratorsSid] = true
		case sid.IsWellKnown(windows.WinLocalSystemSid) && ace.Mask == registry.ALL_ACCESS:
			seen[windows.WinLocalSystemSid] = true
		case sid.IsWellKnown(windows.WinAuthenticatedUserSid) && ace.Mask == registry.READ:
			seen[windows.WinAuthenticatedUserSid] = true
		default:
			return false
		}
	}
	return len(seen) == 3
}

func decodeRecord(data []byte) (*record, error) {
	if len(data) == 0 || len(data) > maxRecord {
		return nil, errJournal
	}
	var r record
	d := json.NewDecoder(bytes.NewReader(data))
	d.DisallowUnknownFields()
	if err := d.Decode(&r); err != nil || !r.valid() || d.Decode(new(any)) != io.EOF || !recordFields(data, false) {
		return nil, errJournal
	}
	for entry := &r; entry != nil; entry = entry.Prior {
		sid, err := windows.StringToSid(entry.OwnerSID)
		if err != nil || sid.String() != entry.OwnerSID {
			return nil, errJournal
		}
	}
	return &r, nil
}

// encoding/json also accepts missing, null, duplicate and case-insensitive
// fields. A missing false or zero in this format can change recovery decisions.
func objectFields(data []byte, required ...string) (map[string]json.RawMessage, bool) {
	d := json.NewDecoder(bytes.NewReader(data))
	if start, err := d.Token(); err != nil || start != json.Delim('{') {
		return nil, false
	}
	fields := make(map[string]json.RawMessage, len(required))
	for d.More() {
		token, err := d.Token()
		name, ok := token.(string)
		if err != nil || !ok || fields[name] != nil {
			return nil, false
		}
		var value json.RawMessage
		if d.Decode(&value) != nil || bytes.Equal(value, []byte("null")) {
			return nil, false
		}
		fields[name] = value
	}
	if end, err := d.Token(); err != nil || end != json.Delim('}') {
		return nil, false
	}
	for _, name := range required {
		if fields[name] == nil {
			return nil, false
		}
	}
	return fields, true
}

func recordFields(data []byte, nested bool) bool {
	fields, ok := objectFields(data, "version", "phase", "request", "ownerSid", "installId", "action", "before", "current", "pipeBefore")
	if !ok {
		return false
	}
	for name, value := range fields {
		switch name {
		case "before", "current", "next":
			s, ok := objectFields(value, "exists", "start", "delayed", "running")
			if !ok || len(s) != 4 {
				return false
			}
		case "prior":
			if nested || !recordFields(value, true) {
				return false
			}
		case "version", "phase", "request", "ownerSid", "installId", "action", "pipeBefore", "removal", "pipeRequested", "confirmed":
		default:
			return false
		}
	}
	return true
}

func (j *machineJournal) read() (*record, error) {
	return readValue(j.key.GetValue)
}

func readValue(get func(string, []byte) (int, uint32, error)) (*record, error) {
	var buf [maxRecord]byte
	n, kind, err := get(recordName, buf[:])
	if errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
		return nil, nil
	}
	if err != nil || kind != registry.BINARY || n < 1 || n > len(buf) {
		return nil, errJournal
	}
	return decodeRecord(buf[:n])
}

func (j *machineJournal) write(r *record) error {
	if r == nil {
		if err := j.key.DeleteValue(recordName); err != nil && !errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
			return errJournal
		}
	} else {
		if !r.valid() {
			return errJournal
		}
		data, err := json.Marshal(r)
		if err != nil || len(data) > maxRecord {
			return errJournal
		}
		if err = j.key.SetBinaryValue(recordName, data); err != nil {
			return errJournal
		}
	}
	code, _, _ := flushKey.Call(uintptr(j.key))
	if code != 0 {
		return errJournal
	}
	return nil
}
