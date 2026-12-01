package agentservice

import (
	"context"
	"errors"
	"path/filepath"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

const defaultPipe = `\\.\pipe\openssh-ssh-agent`

type inboxService struct {
	handle  windows.Handle
	install *trayProcess
	image   string
}

func openInbox(tray *trayProcess, writable bool) (*inboxService, error) {
	system, err := windows.GetSystemDirectory()
	if err != nil {
		return nil, err
	}
	manager, err := windows.OpenSCManager(nil, nil, windows.SC_MANAGER_CONNECT)
	if err != nil {
		return nil, err
	}
	defer windows.CloseServiceHandle(manager)
	name, _ := windows.UTF16PtrFromString("ssh-agent")
	access := uint32(windows.SERVICE_QUERY_CONFIG | windows.SERVICE_QUERY_STATUS)
	if writable {
		access |= windows.SERVICE_CHANGE_CONFIG | windows.SERVICE_START | windows.SERVICE_STOP
	}
	h, err := windows.OpenService(manager, name, access)
	if err != nil && !errors.Is(err, windows.ERROR_SERVICE_DOES_NOT_EXIST) {
		return nil, err
	}
	return &inboxService{handle: h, install: tray, image: filepath.Join(system, "OpenSSH", "ssh-agent.exe")}, nil
}

func (s *inboxService) close() {
	if s.handle != 0 {
		_ = windows.CloseServiceHandle(s.handle)
	}
}

func (s *inboxService) configuration() (snapshot, error) {
	var configBytes [8192]byte // QueryServiceConfig's documented maximum buffer.
	var needed uint32
	config := (*windows.QUERY_SERVICE_CONFIG)(unsafe.Pointer(&configBytes[0]))
	if err := windows.QueryServiceConfig(s.handle, config, uint32(len(configBytes)), &needed); err != nil {
		return snapshot{}, err
	}
	if config.BinaryPathName == nil || config.ServiceType != windows.SERVICE_WIN32_OWN_PROCESS {
		return snapshot{}, errUnsettled
	}
	image := windows.UTF16PtrToString(config.BinaryPathName)
	if len(image) >= 2 && image[0] == '"' && image[len(image)-1] == '"' {
		image = image[1 : len(image)-1]
	}
	// Expand only the OS machine root used by the inbox registration, never
	// the administrator's environment or an arbitrary service argument.
	const root = `%SystemRoot%\`
	if len(image) >= len(root) && strings.EqualFold(image[:len(root)], root) {
		win, err := windows.GetSystemWindowsDirectory()
		if err != nil {
			return snapshot{}, err
		}
		image = win + `\` + image[len(root):]
	}
	if !strings.EqualFold(image, s.image) {
		return snapshot{}, errUnsettled
	}
	var delayed windows.SERVICE_DELAYED_AUTO_START_INFO
	if err := windows.QueryServiceConfig2(s.handle, windows.SERVICE_CONFIG_DELAYED_AUTO_START_INFO,
		(*byte)(unsafe.Pointer(&delayed)), uint32(unsafe.Sizeof(delayed)), &needed); err != nil {
		return snapshot{}, err
	}
	state := snapshot{Exists: true, Start: config.StartType, Delayed: delayed.IsDelayedAutoStartUp != 0}
	if !state.valid() {
		return snapshot{}, errUnsettled
	}
	return state, nil
}

func (s *inboxService) status() (windows.SERVICE_STATUS_PROCESS, error) {
	var state windows.SERVICE_STATUS_PROCESS
	var needed uint32
	err := windows.QueryServiceStatusEx(s.handle, windows.SC_STATUS_PROCESS_INFO, (*byte)(unsafe.Pointer(&state)), uint32(unsafe.Sizeof(state)), &needed)
	return state, err
}

func waitPoll(ctx context.Context) error {
	timer := time.NewTimer(100 * time.Millisecond)
	defer timer.Stop()
	select {
	case <-timer.C:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	}
}

func (s *inboxService) read(ctx context.Context) (snapshot, error) {
	if err := ctx.Err(); err != nil {
		return snapshot{}, err
	}
	if s.handle == 0 {
		// A service installed after preflight is an external change.
		probe, err := openInbox(s.install, false)
		if err != nil {
			return snapshot{}, err
		}
		defer probe.close()
		if probe.handle != 0 {
			return snapshot{}, errUnsettled
		}
		return snapshot{}, nil
	}
	for {
		if err := ctx.Err(); err != nil {
			return snapshot{}, err
		}
		st, err := s.status()
		if err != nil {
			return snapshot{}, err
		}
		switch st.CurrentState {
		case windows.SERVICE_RUNNING, windows.SERVICE_STOPPED:
			now, err := s.configuration()
			now.Running = st.CurrentState == windows.SERVICE_RUNNING
			return now, err
		case windows.SERVICE_STOP_PENDING, windows.SERVICE_START_PENDING:
			if err := waitPoll(ctx); err != nil {
				return snapshot{}, errUnsettled
			}
		default:
			return snapshot{}, errUnsettled
		}
	}
}

func (s *inboxService) pipe() (pipeOwner, error) {
	path, _ := windows.UTF16PtrFromString(defaultPipe)
	h, err := windows.CreateFile(path, 0, 0, nil, windows.OPEN_EXISTING, windows.SECURITY_SQOS_PRESENT|windows.SECURITY_ANONYMOUS, 0)
	if errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
		return noPipe, nil
	}
	if err != nil {
		return otherPipe, err
	}
	defer windows.CloseHandle(h)
	var pid uint32
	if err := windows.GetNamedPipeServerProcessId(h, &pid); err != nil || pid == 0 {
		return otherPipe, errUnsettled
	}
	if s.handle != 0 {
		state, err := s.status()
		if err != nil {
			return otherPipe, err
		}
		if state.CurrentState == windows.SERVICE_RUNNING && state.ProcessId == pid {
			return inboxPipe, nil
		}
	}
	if s.install != nil && s.install.ownsCore(pid) {
		return trayCorePipe, nil
	}
	return otherPipe, nil
}

func (s *inboxService) apply(ctx context.Context, before, next snapshot) error {
	now, err := s.read(ctx)
	if err != nil || now != before || s.handle == 0 {
		return errUnsettled
	}
	switch {
	case before.Running != next.Running:
		if next.Running {
			err = windows.StartService(s.handle, 0, nil)
		} else {
			var status windows.SERVICE_STATUS
			err = windows.ControlService(s.handle, windows.SERVICE_CONTROL_STOP, &status)
		}
	case before.Start != next.Start:
		err = windows.ChangeServiceConfig(s.handle, windows.SERVICE_NO_CHANGE, next.Start, windows.SERVICE_NO_CHANGE, nil, nil, nil, nil, nil, nil, nil)
	case before.Delayed != next.Delayed:
		var delayed windows.SERVICE_DELAYED_AUTO_START_INFO
		if next.Delayed {
			delayed.IsDelayedAutoStartUp = 1
		}
		err = windows.ChangeServiceConfig2(s.handle, windows.SERVICE_CONFIG_DELAYED_AUTO_START_INFO, (*byte)(unsafe.Pointer(&delayed)))
	default:
		return errUnsettled
	}
	if errors.Is(err, windows.ERROR_SERVICE_REQUEST_TIMEOUT) {
		return errUnsettled
	}
	if err != nil {
		return err
	}
	wait, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	for {
		value, err := s.read(wait)
		if err != nil {
			return errUnsettled
		}
		if value == next {
			return nil
		}
		if value != before || waitPoll(wait) != nil {
			return errUnsettled
		}
	}
}
