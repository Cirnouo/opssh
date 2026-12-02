package agentservice

import (
	"bufio"
	"bytes"
	"context"
	"crypto/sha256"
	"errors"
	"io"
	"net"
	"os"
	"path/filepath"
	"strings"
	"time"
	"unsafe"

	"github.com/Microsoft/go-winio"
	"golang.org/x/sys/windows"
)

func removalPipe(nonce string) string { return `\\.\pipe\opssh-msi-remove-` + nonce }

func installerProcess(pid uint32, sid string) (windows.Handle, error) {
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return 0, err
	}
	name, err := imageName(h)
	sys, sysErr := windows.GetSystemDirectory()
	var session, ownSession uint32
	ok := err == nil && sysErr == nil && strings.EqualFold(name, filepath.Join(sys, "msiexec.exe")) &&
		windows.ProcessIdToSessionId(pid, &session) == nil && windows.ProcessIdToSessionId(windows.GetCurrentProcessId(), &ownSession) == nil &&
		session == ownSession
	user, err := processSID(h, pid, session)
	if !ok || err != nil || user != sid || !live(h) {
		_ = windows.CloseHandle(h)
		return 0, errParticipant
	}
	return h, nil
}

func maintenanceDigest(h windows.Handle) ([]byte, error) {
	name, err := imageName(h)
	if err != nil || !strings.EqualFold(filepath.Base(name), "opssh-install-maintenance.exe") {
		return nil, errParticipant
	}
	file, err := os.Open(name)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	sum := sha256.New()
	n, err := io.Copy(sum, io.LimitReader(file, 32<<20+1))
	if err != nil || n == 0 || n > 32<<20 {
		return nil, errParticipant
	}
	return sum.Sum(nil), nil
}

// A signal executable must have been created by this installation's client or
// by the Windows Installer service. Compare lifetimes at every ancestry edge.
func installerAncestor(h windows.Handle, origin windows.Handle, sys string, depth int) bool {
	if depth == 0 || !live(h) {
		return false
	}
	var data windows.PROCESS_BASIC_INFORMATION
	if windows.NtQueryInformationProcess(h, windows.ProcessBasicInformation, unsafe.Pointer(&data), uint32(unsafe.Sizeof(data)), nil) != nil {
		return false
	}
	pid := uint32(data.InheritedFromUniqueProcessId)
	parent, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(parent)
	older, e1 := started(parent)
	younger, e2 := started(h)
	name, e3 := imageName(parent)
	if e1 != nil || e2 != nil || e3 != nil || older >= younger || !live(parent) {
		return false
	}
	if strings.EqualFold(name, filepath.Join(sys, "msiexec.exe")) {
		originID, e := windows.GetProcessId(origin)
		if e == nil && originID == pid && live(origin) {
			return true
		}
		var session uint32
		if windows.ProcessIdToSessionId(pid, &session) == nil {
			sid, e := processSID(parent, pid, session)
			if e == nil && sid == "S-1-5-18" {
				return true
			}
		}
	} else if !strings.EqualFold(name, filepath.Join(sys, "rundll32.exe")) {
		return false
	}
	return installerAncestor(parent, origin, sys, depth-1)
}

func boundSignal(c net.Conn, origin windows.Handle, own []byte, sid string) bool {
	fd, ok := c.(interface{ Fd() uintptr })
	var pid, session uint32
	if !ok || windows.GetNamedPipeClientProcessId(windows.Handle(fd.Fd()), &pid) != nil ||
		windows.ProcessIdToSessionId(pid, &session) != nil {
		return false
	}
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(h)
	user, err := processSID(h, pid, session)
	if err != nil || user != sid && user != "S-1-5-18" {
		return false
	}
	other, err := maintenanceDigest(h)
	sys, e := windows.GetSystemDirectory()
	return err == nil && e == nil && bytes.Equal(other, own) && installerAncestor(h, origin, sys, 5) && live(h)
}

// ArmRemoval holds one explicit UAC grant for one per-user uninstall. It does
// no SCM work until the verified deferred action asks for the prepare phase.
func ArmRemoval(ctx context.Context, r RemovalRequest, parent string) int {
	pid, ok := processID(parent)
	if !ok || !r.Valid() || r.Scope != "user" || !windows.GetCurrentProcessToken().IsElevated() {
		return RemovalFailed
	}
	origin, err := installerProcess(pid, r.UserSID)
	if err != nil {
		return RemovalFailed
	}
	defer windows.CloseHandle(origin)
	if result := InstallerRemoval(ctx, "inspect", r); result != RemovalOK {
		return result
	}
	own, err := maintenanceDigest(windows.CurrentProcess())
	if err != nil {
		return RemovalFailed
	}
	listener, err := winio.ListenPipe(removalPipe(r.Nonce), &winio.PipeConfig{
		SecurityDescriptor: "D:P(D;;GA;;;NU)(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x12019b;;;" + r.UserSID + ")",
		InputBufferSize:    64, OutputBufferSize: 64,
	})
	if err != nil {
		return RemovalFailed
	}
	defer listener.Close()
	alive, cancel := context.WithCancel(ctx)
	defer cancel()
	stop := context.AfterFunc(alive, func() { _ = listener.Close() })
	defer stop()
	go func() {
		ticker := time.NewTicker(250 * time.Millisecond)
		defer ticker.Stop()
		for {
			select {
			case <-ticker.C:
				if !live(origin) {
					cancel()
					return
				}
			case <-alive.Done():
				return
			}
		}
	}()
	prepared := false
	for range 64 {
		c, err := listener.Accept()
		if err != nil {
			break
		}
		result, finished := func() (int, bool) {
			defer c.Close()
			if !boundSignal(c, origin, own, r.UserSID) {
				return RemovalFailed, false
			}
			_ = c.SetReadDeadline(time.Now().Add(3 * time.Second))
			action, e := readLine(bufio.NewReaderSize(c, 64))
			if e != nil {
				return RemovalFailed, false
			}
			code := RemovalFailed
			switch action {
			case "ready":
				code = RemovalOK
			case "prepare":
				code = InstallerRemoval(alive, action, r)
				prepared = code == RemovalOK || code == RemovalAbsent
			case "commit", "rollback", "cleanup":
				if prepared || action == "rollback" {
					code = InstallerRemoval(alive, action, r)
				}
			}
			_ = c.SetDeadline(time.Now().Add(4 * time.Second))
			_, _ = c.Write([]byte{byte(code)})
			var ack [1]byte
			_, _ = io.ReadFull(c, ack[:])
			return code, (action == "cleanup" || action == "rollback") && (code == RemovalOK || code == RemovalUnowned || code == RemovalAbsent)
		}()
		if finished {
			return result
		}
	}
	// Windows Installer may still roll back or resume. Keep the protected
	// pending receipt until its registered installation can be reconciled.
	return RemovalPending
}

func SignalRemoval(ctx context.Context, action, nonce, broker string) int {
	pid, ok := processID(broker)
	if !ok || !lowerHex(nonce, 32) || action != "ready" && action != "prepare" && action != "commit" && action != "rollback" && action != "cleanup" {
		return RemovalFailed
	}
	dial, cancel := context.WithTimeout(ctx, 7*time.Second)
	defer cancel()
	var c net.Conn
	var err error
	for {
		c, err = winio.DialPipeAccess(dial, removalPipe(nonce), windows.FILE_READ_DATA|windows.FILE_WRITE_DATA|windows.FILE_READ_ATTRIBUTES|windows.SYNCHRONIZE)
		if action != "ready" || !errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
			break
		}
		var session uint32
		if windows.ProcessIdToSessionId(pid, &session) != nil || waitPoll(dial) != nil {
			return RemovalPending
		}
	}
	if err != nil {
		return RemovalPending
	}
	defer c.Close()
	fd, ok := c.(interface{ Fd() uintptr })
	var actual uint32
	if !ok || windows.GetNamedPipeServerProcessId(windows.Handle(fd.Fd()), &actual) != nil || actual != pid {
		return RemovalFailed
	}
	_ = c.SetDeadline(time.Now().Add(55 * time.Second))
	if _, err := io.WriteString(c, action+"\n"); err != nil {
		return RemovalPending
	}
	var reply [1]byte
	if _, err := io.ReadFull(c, reply[:]); err != nil {
		return RemovalPending
	}
	code := int(reply[0])
	if code != RemovalOK && (code < RemovalUnowned || code > RemovalFailed) {
		return RemovalFailed
	}
	_, _ = c.Write([]byte{1})
	return code
}
