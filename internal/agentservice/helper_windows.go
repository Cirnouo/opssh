package agentservice

import (
	"bufio"
	"context"
	"errors"
	"io"
	"strconv"
	"strings"
	"time"
	"unsafe"

	"github.com/Microsoft/go-winio"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

type pipeFile interface {
	io.ReadWriteCloser
	SetWriteDeadline(time.Time) error
}

func readLine(r *bufio.Reader) (string, error) {
	line, err := r.ReadSlice('\n')
	if err != nil || len(line) > 64 {
		return "", errParticipant
	}
	line = line[:len(line)-1]
	if len(line) > 0 && line[len(line)-1] == '\r' {
		line = line[:len(line)-1]
	}
	if len(line) == 0 {
		return "", errParticipant
	}
	for _, c := range line {
		if !(c >= 'a' && c <= 'z' || c == '-') {
			return "", errParticipant
		}
	}
	return string(line), nil
}

func connectTray(nonce string, pid uint32) (pipeFile, *trayProcess, error) {
	p, _ := windows.UTF16PtrFromString(`\\.\pipe\opssh-service-` + nonce)
	const access = windows.FILE_READ_DATA | windows.FILE_WRITE_DATA | windows.FILE_READ_ATTRIBUTES | windows.SYNCHRONIZE
	h, err := windows.CreateFile(p, access, 0, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OVERLAPPED|windows.SECURITY_SQOS_PRESENT|windows.SECURITY_ANONYMOUS, 0)
	if err != nil {
		return nil, nil, err
	}
	ok := false
	defer func() {
		if !ok {
			_ = windows.CloseHandle(h)
		}
	}()
	var server uint32
	if windows.GetNamedPipeServerProcessId(h, &server) != nil || server != pid {
		return nil, nil, errParticipant
	}
	// FilePipeLocalInformation independently verifies the single-instance,
	// local byte pipe underlying this connection.
	var info struct{ Type, Configuration, Maximum, Instances, Inbound, Available, Outbound, Quota, State, End uint32 }
	var ios windows.IO_STATUS_BLOCK
	if windows.NtQueryInformationFile(h, &ios, (*byte)(unsafe.Pointer(&info)), uint32(unsafe.Sizeof(info)), 24) != nil ||
		info.Type != windows.FILE_PIPE_BYTE_STREAM_TYPE|windows.FILE_PIPE_REJECT_REMOTE_CLIENTS || info.Maximum != 1 ||
		info.Configuration != windows.FILE_PIPE_FULL_DUPLEX || info.End != windows.FILE_PIPE_CLIENT_END || info.State != windows.FILE_PIPE_CONNECTED_STATE {
		return nil, nil, errParticipant
	}
	tray, err := openTray(pid)
	if err != nil {
		return nil, nil, err
	}
	file, err := winio.NewOpenFile(h)
	if err != nil {
		_ = windows.CloseHandle(tray.h)
		return nil, nil, err
	}
	ok = true
	return file.(pipeFile), tray, nil
}

type pipePeer struct {
	file     pipeFile
	lines    chan string
	stopped  chan struct{}
	gone     chan struct{}
	doneSent bool
}

func (p *pipePeer) listen(cancel context.CancelFunc) {
	defer close(p.gone)
	defer cancel()
	reader := bufio.NewReaderSize(p.file, 64)
	for range 64 {
		value, err := readLine(reader)
		if err != nil {
			return
		}
		if value == "cancel" {
			cancel()
			continue
		}
		select {
		case p.lines <- value:
		case <-p.stopped:
			return
		}
	}
}

func (p *pipePeer) event(ctx context.Context, value string) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	deadline := time.Now().Add(5 * time.Second)
	if d, ok := ctx.Deadline(); ok && d.Before(deadline) {
		deadline = d
	}
	if p.file.SetWriteDeadline(deadline) != nil {
		return errParticipant
	}
	text := value + "\n"
	n, err := io.WriteString(p.file, text)
	if err != nil || n != len(text) {
		return errParticipant
	}
	return nil
}

func (p *pipePeer) receive(ctx context.Context) (string, error) {
	select {
	case line := <-p.lines:
		return line, nil
	case <-p.gone:
		return "", errParticipant
	case <-ctx.Done():
		return "", ctx.Err()
	}
}

func (p *pipePeer) call(ctx context.Context, value string) error {
	if err := p.event(ctx, value); err != nil {
		return err
	}
	if value == "done" {
		p.doneSent = true
	}
	// Even after cancel, drain the unique outstanding callback reply before
	// starting compensation. On timeout retire the transport so a late ACK
	// cannot acknowledge a different callback.
	wait, cancel := context.WithTimeout(context.Background(), 12*time.Second)
	defer cancel()
	line, err := p.receive(wait)
	if err != nil || line != "ok" && line != "fail" {
		_ = p.file.Close()
		return errParticipant
	}
	if line == "fail" {
		return errParticipant
	}
	return nil
}

func arguments(args []string) (string, uint32, bool) {
	if len(args) != 2 || !lowerHex(args[0], 32) {
		return "", 0, false
	}
	id, ok := processID(args[1])
	if !ok {
		return "", 0, false
	}
	return args[0], id, true
}

func processID(text string) (uint32, bool) {
	id, err := strconv.ParseUint(text, 10, 32)
	return uint32(id), err == nil && id != 0 && strconv.FormatUint(id, 10) == text
}

// RunHelper serves exactly one authenticated tray invocation. It never opens
// the core control channel and cannot be used to run a general SCM command.
func RunHelper(args []string) bool {
	nonce, pid, ok := arguments(args)
	if !ok || !windows.GetCurrentProcessToken().IsElevated() {
		return false
	}
	file, tray, err := connectTray(nonce, pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(tray.h)
	session, end := context.WithTimeout(context.Background(), 2*time.Minute)
	defer end()
	ctx, cancel := context.WithCancel(session)
	defer cancel()
	peer := &pipePeer{file: file, lines: make(chan string), stopped: make(chan struct{}), gone: make(chan struct{})}
	go peer.listen(cancel)
	stopWatch := make(chan struct{})
	go func() {
		defer close(stopWatch)
		tick := time.NewTicker(100 * time.Millisecond)
		defer tick.Stop()
		for {
			select {
			case <-session.Done():
				return
			case <-peer.stopped:
				return
			case <-tick.C:
				if !live(tray.h) {
					cancel()
					return
				}
			}
		}
	}()
	defer func() { close(peer.stopped); _ = file.Close(); <-peer.gone; <-stopWatch }()
	if peer.event(ctx, "ready") != nil {
		return false
	}
	start, stop := context.WithTimeout(ctx, 15*time.Second)
	action, err := peer.receive(start)
	stop()
	if err != nil || action != enable && action != restore && action != abortEnable || ctx.Err() != nil || !live(tray.h) {
		return false
	}
	result := runMachine(ctx, tray.owner, nonce, action, false, tray, peer)
	if result != "done" && !peer.doneSent {
		_ = peer.event(session, result)
	}
	return result == "done"
}

func runMachine(ctx context.Context, owner binding, nonce, action string, removal bool, tray *trayProcess, peer participant) string {
	guard, err := acquireGuard()
	if err != nil {
		return "busy"
	}
	defer windows.CloseHandle(guard)
	j, err := openJournal(registry.SET_VALUE, !removal)
	if err != nil {
		if removal && errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
			return "unowned"
		}
		return pending
	}
	defer j.key.Close()
	s, err := openInbox(tray, true)
	if err != nil {
		return pending
	}
	defer s.close()
	return (transaction{store: j, service: s, peer: peer}).run(ctx, owner, nonce, action, removal)
}

// RestoreForRemoval is an in-process entry point for a trusted installer action.
// Its caller derives the installed directory and original user SID from the MSI
// installation context. Only a matching machine claim authorizes the restoration.
// The installer owns pipe release, its local changes, rollback, and final commit
// confirmation through the same bounded steps as the tray.
func RestoreForRemoval(ctx context.Context, ownerSID, directory, request string, step func(context.Context, string) error) string {
	if step == nil || !lowerHex(request, 32) || !windows.GetCurrentProcessToken().IsElevated() {
		return "failed"
	}
	sid, err := windows.StringToSid(ownerSID)
	if err != nil || sid.String() != ownerSID || !strings.HasPrefix(ownerSID, "S-1-") {
		return "failed"
	}
	id, err := InstallationID(directory)
	if err != nil {
		return "failed"
	}
	wait, cancel := context.WithTimeout(ctx, 2*time.Minute)
	defer cancel()
	return runMachine(wait, binding{ownerSID, id}, request, restore, true, nil, installerStep(step))
}

type installerStep func(context.Context, string) error

func (s installerStep) event(ctx context.Context, name string) error { return s(ctx, name) }
func (s installerStep) call(ctx context.Context, name string) error  { return s(ctx, name) }
