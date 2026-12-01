package agentservice

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"syscall"
	"testing"
	"time"

	"golang.org/x/sys/windows"
)

// Exercise the production process/pipe identity checks using ordinary tokens
// and a random local pipe. No SCM or machine journal is opened in this test.
func TestNativeHelperPeer(t *testing.T) {
	switch os.Getenv("OPSSH_TEST_SERVICE_PEER") {
	case "core":
		_, _ = io.Copy(io.Discard, os.Stdin)
	case "helper":
		pid, err := strconv.ParseUint(os.Getenv("OPSSH_TEST_TRAY_PID"), 10, 32)
		if err != nil {
			t.Fatal("missing fixture tray identity")
		}
		pipe, tray, err := connectTray(os.Getenv("OPSSH_TEST_PIPE_NONCE"), uint32(pid))
		if err != nil {
			t.Fatal("could not authenticate the fixture tray pipe and process")
		}
		defer pipe.Close()
		defer windows.CloseHandle(tray.h)
		user, err := windows.GetCurrentProcessToken().GetTokenUser()
		if err != nil || tray.owner.OwnerSID != user.User.Sid.String() {
			t.Fatal("incorrect initiating user identity")
		}
		core, err := strconv.ParseUint(os.Getenv("OPSSH_TEST_CORE_PID"), 10, 32)
		if err != nil || !tray.ownsCore(uint32(core)) || tray.ownsCore(uint32(pid)) {
			t.Fatal("incorrect supervised core identity")
		}
	case "tray":
		self, err := os.Executable()
		if err != nil {
			t.Fatal("fixture path unavailable")
		}
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		core := fixtureProcess(ctx, filepath.Join(filepath.Dir(self), "opssh-core.exe"), "core")
		input, err := core.StdinPipe()
		if err != nil || core.Start() != nil {
			t.Fatal("could not start the disposable core peer")
		}
		defer func() { _ = input.Close(); _ = core.Wait() }()
		var nonce [16]byte
		if _, err := rand.Read(nonce[:]); err != nil {
			t.Fatal("fixture identity unavailable")
		}
		token := hex.EncodeToString(nonce[:])
		name, _ := windows.UTF16PtrFromString(`\\.\pipe\opssh-service-` + token)
		server, err := windows.CreateNamedPipe(name, windows.PIPE_ACCESS_DUPLEX|windows.FILE_FLAG_FIRST_PIPE_INSTANCE,
			windows.PIPE_REJECT_REMOTE_CLIENTS, 1, 256, 256, 0, nil)
		if err != nil {
			t.Fatal("could not open disposable local pipe")
		}
		defer windows.CloseHandle(server)
		helper := fixtureProcess(ctx, filepath.Join(filepath.Dir(self), "opssh-agent-helper.exe"), "helper")
		helper.Env = append(helper.Env, "OPSSH_TEST_PIPE_NONCE="+token, "OPSSH_TEST_TRAY_PID="+strconv.Itoa(os.Getpid()), "OPSSH_TEST_CORE_PID="+strconv.Itoa(core.Process.Pid))
		if err := helper.Run(); err != nil {
			t.Fatal("native helper identity check failed")
		}
	default:
		temp := t.TempDir()
		self, err := os.Executable()
		if err != nil {
			t.Fatal("fixture path unavailable")
		}
		for _, name := range []string{"opssh-tray.exe", "opssh-core.exe", "opssh-agent-helper.exe"} {
			if !copyTestExecutable(self, filepath.Join(temp, name)) {
				t.Fatal("could not prepare disposable peer images")
			}
		}
		ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
		defer cancel()
		if err := fixtureProcess(ctx, filepath.Join(temp, "opssh-tray.exe"), "tray").Run(); err != nil {
			t.Fatal("native tray/helper identity fixture failed")
		}
	}
}

func fixtureProcess(ctx context.Context, path, role string) *exec.Cmd {
	cmd := exec.CommandContext(ctx, path, "-test.run=^TestNativeHelperPeer$")
	cmd.Env = append(os.Environ(), "OPSSH_TEST_SERVICE_PEER="+role)
	cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true}
	cmd.Stdout = os.Stdout
	cmd.Stderr = os.Stderr
	return cmd
}

func copyTestExecutable(from, to string) bool {
	input, err := os.Open(from)
	if err != nil {
		return false
	}
	defer input.Close()
	out, err := os.OpenFile(to, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0700)
	if err != nil {
		return false
	}
	_, err = io.Copy(out, input)
	return out.Close() == nil && err == nil
}
