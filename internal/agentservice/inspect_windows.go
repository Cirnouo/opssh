package agentservice

import (
	"context"
	"encoding/json"
	"io"
	"reflect"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

// A tray only needs its relationship to the protected receipt. No path, SID,
// install identifier, nonce or process identifier leaves the inspector.
type inspection struct {
	Version   int      `json:"version"`
	Service   snapshot `json:"service"`
	Pipe      string   `json:"pipe"`
	Claim     string   `json:"claim"`
	Match     bool     `json:"match"`
	Confirmed bool     `json:"confirmed"`
	Drift     bool     `json:"drift"`
}

func inspect(ctx context.Context, owner binding, request string, receipt func() (*record, error), service machine) (inspection, error) {
	r, err := receipt()
	if err != nil || r != nil && !r.valid() {
		return inspection{}, errJournal
	}
	s, err := service.read(ctx)
	if err != nil || !s.valid() {
		return inspection{}, errUnsettled
	}
	pipe, err := service.pipe()
	if err != nil || pipe > otherPipe {
		pipe = otherPipe
	}
	again, err := service.read(ctx)
	if err != nil || again != s {
		return inspection{}, errUnsettled
	}
	after, err := receipt()
	if err != nil || !reflect.DeepEqual(r, after) || ctx.Err() != nil {
		return inspection{}, errUnsettled
	}
	result := inspection{Version: 1, Service: s, Pipe: [...]string{"none", "inbox", "self", "other"}[pipe], Claim: "none"}
	if r == nil {
		return result, nil
	}
	if r.binding != owner {
		result.Claim = "other"
		if r.Phase == released && r.Confirmed {
			result.Claim, result.Confirmed = released, true
		}
		return result, nil
	}
	result.Claim, result.Confirmed = r.Phase, r.Confirmed
	result.Match = request != "" && r.Request == request
	result.Drift = s != r.Current && (r.Next == nil || s != *r.Next)
	return result, nil
}

// Inspect is the fixed, read-only companion to RunHelper. An ordinary tray
// starts its bundled child directly with a redirected stdout handle.
func Inspect(args []string, output io.Writer) bool {
	if len(args) != 1 && len(args) != 2 || output == nil {
		return false
	}
	pid, ok := processID(args[0])
	if !ok {
		return false
	}
	request := ""
	if len(args) == 2 {
		request = args[1]
		if !lowerHex(request, 32) {
			return false
		}
	}
	var basic windows.PROCESS_BASIC_INFORMATION
	if windows.NtQueryInformationProcess(windows.CurrentProcess(), windows.ProcessBasicInformation, unsafe.Pointer(&basic),
		uint32(unsafe.Sizeof(basic)), nil) != nil || basic.InheritedFromUniqueProcessId != uintptr(pid) {
		return false
	}
	tray, err := openTray(pid)
	if err != nil {
		return false
	}
	defer windows.CloseHandle(tray.h)
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil || user.User.Sid.String() != tray.owner.OwnerSID {
		return false
	}
	service, err := openInbox(tray, false)
	if err != nil {
		return false
	}
	defer service.close()
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	result, err := inspect(ctx, tray.owner, request, readReceipt, service)
	return err == nil && live(tray.h) && json.NewEncoder(output).Encode(result) == nil
}
