package agentservice

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"unsafe"

	"golang.org/x/sys/windows"
)

type trayProcess struct {
	h            windows.Handle
	pid, session uint32
	created      int64
	owner        binding
	runtimeID    string
}

func live(h windows.Handle) bool {
	state, err := windows.WaitForSingleObject(h, 0)
	return err == nil && state == uint32(windows.WAIT_TIMEOUT)
}

func imageName(h windows.Handle) (string, error) {
	buf := make([]uint16, 32768)
	size := uint32(len(buf))
	if err := windows.QueryFullProcessImageName(h, 0, &buf[0], &size); err != nil {
		return "", err
	}
	if size == 0 || size >= uint32(len(buf)) {
		return "", errParticipant
	}
	return windows.UTF16ToString(buf[:size]), nil
}

// InstallationID is reproducible across upgrades at the same local install
// location. Neither the user's path nor an administrator's profile is stored.
func InstallationID(directory string) (string, error) {
	if !filepath.IsAbs(directory) {
		return "", errParticipant
	}
	name, err := windows.UTF16PtrFromString(directory)
	if err != nil {
		return "", err
	}
	h, err := windows.CreateFile(name, windows.FILE_READ_ATTRIBUTES, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE,
		nil, windows.OPEN_EXISTING, windows.FILE_FLAG_BACKUP_SEMANTICS, 0)
	if err != nil {
		return "", err
	}
	defer windows.CloseHandle(h)
	buf := make([]uint16, 32768)
	const volumeNameGUID = 1
	n, err := windows.GetFinalPathNameByHandle(h, &buf[0], uint32(len(buf)), volumeNameGUID)
	if err != nil || n == 0 || int(n) >= len(buf) {
		return "", errParticipant
	}
	canonical := windows.UTF16ToString(buf[:n])
	if !strings.HasPrefix(canonical, `\\?\Volume{`) {
		return "", errParticipant
	}
	sum := sha256.Sum256([]byte(canonical))
	return hex.EncodeToString(sum[:]), nil
}

func started(h windows.Handle) (int64, error) {
	var created, exit, kernel, user windows.Filetime
	err := windows.GetProcessTimes(h, &created, &exit, &kernel, &user)
	return created.Nanoseconds(), err
}

// With an over-the-shoulder credential prompt the admin may be unable to open
// the tray's primary token. Terminal Services supplies the user SID for the
// same live process and session without enabling debug or impersonation rights.
func processSID(h windows.Handle, pid, session uint32) (string, error) {
	var token windows.Token
	if err := windows.OpenProcessToken(h, windows.TOKEN_QUERY, &token); err == nil {
		defer token.Close()
		user, err := token.GetTokenUser()
		if err != nil {
			return "", err
		}
		return user.User.Sid.String(), nil
	} else if !errors.Is(err, windows.ERROR_ACCESS_DENIED) {
		return "", err
	}
	type processInfo struct {
		Session, PID uint32
		Name         *uint16
		SID          *windows.SID
	}
	var items *processInfo
	var count uint32
	proc := windows.NewLazySystemDLL("wtsapi32.dll").NewProc("WTSEnumerateProcessesW")
	ok, _, err := proc.Call(0, 0, 1, uintptr(unsafe.Pointer(&items)), uintptr(unsafe.Pointer(&count)))
	if ok == 0 {
		return "", err
	}
	defer windows.WTSFreeMemory(uintptr(unsafe.Pointer(items)))
	if items == nil || count > 65536 {
		return "", errParticipant
	}
	for _, entry := range unsafe.Slice(items, count) {
		if entry.PID == pid && entry.Session == session && entry.SID != nil && entry.SID.IsValid() && live(h) {
			return entry.SID.String(), nil
		}
	}
	return "", errParticipant
}

func openTray(pid uint32) (*trayProcess, error) {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return nil, err
	}
	ok := false
	defer func() {
		if !ok {
			_ = windows.CloseHandle(h)
		}
	}()
	var session, ownSession uint32
	if windows.ProcessIdToSessionId(pid, &session) != nil || windows.ProcessIdToSessionId(windows.GetCurrentProcessId(), &ownSession) != nil || session != ownSession || !live(h) {
		return nil, errParticipant
	}
	tray, err := imageName(h)
	if err != nil || !strings.EqualFold(filepath.Base(tray), "opssh-tray.exe") {
		return nil, errParticipant
	}
	self, err := imageName(windows.CurrentProcess())
	if err != nil || !strings.EqualFold(filepath.Base(self), "opssh-agent-helper.exe") {
		return nil, errParticipant
	}
	id, err := InstallationID(filepath.Dir(tray))
	if err != nil {
		return nil, err
	}
	selfID, err := InstallationID(filepath.Dir(self))
	if err != nil || selfID != id {
		return nil, errParticipant
	}
	receiptID := id
	runtimeDir := filepath.Dir(tray)
	if strings.EqualFold(filepath.Base(runtimeDir), "opssh-runtime") {
		root := filepath.Dir(runtimeDir)
		launcher, err := os.Lstat(filepath.Join(root, "opssh.exe"))
		if err != nil || !launcher.Mode().IsRegular() {
			return nil, errParticipant
		}
		receiptID, err = InstallationID(root)
		if err != nil {
			return nil, err
		}
	}
	sid, err := processSID(h, pid, session)
	if err != nil || sid == "" {
		return nil, errParticipant
	}
	born, err := started(h)
	if err != nil || !live(h) {
		return nil, errParticipant
	}
	selfBorn, err := started(windows.CurrentProcess())
	if err != nil || born >= selfBorn {
		return nil, errParticipant
	}
	ok = true
	return &trayProcess{h: h, pid: pid, session: session, created: born, runtimeID: id, owner: binding{sid, receiptID}}, nil
}

func (t *trayProcess) ownsCore(pid uint32) bool {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(h)
	var session uint32
	if windows.ProcessIdToSessionId(pid, &session) != nil || session != t.session {
		return false
	}
	var basic windows.PROCESS_BASIC_INFORMATION
	if windows.NtQueryInformationProcess(h, windows.ProcessBasicInformation, unsafe.Pointer(&basic), uint32(unsafe.Sizeof(basic)), nil) != nil ||
		basic.InheritedFromUniqueProcessId != uintptr(t.pid) {
		return false
	}
	born, err := started(h)
	if err != nil || born <= t.created {
		return false
	}
	name, err := imageName(h)
	if err != nil || !strings.EqualFold(filepath.Base(name), "opssh-core.exe") {
		return false
	}
	install, err := InstallationID(filepath.Dir(name))
	if err != nil || install != t.runtimeID {
		return false
	}
	sid, err := processSID(h, pid, session)
	return err == nil && sid == t.owner.OwnerSID && live(h) && live(t.h)
}
