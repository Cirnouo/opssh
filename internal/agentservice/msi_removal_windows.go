package agentservice

import (
	"context"
	"errors"
	"path/filepath"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

// The MSI supplies its registered runtime directory fingerprint. No filesystem
// target or service name is accepted from an installer command line.
type RemovalRequest struct {
	Product, Scope, UserSID, Nonce, InstallID string
}

const (
	RemovalOK        = 0
	RemovalUnowned   = 10
	RemovalAbsent    = 11
	RemovalElsewhere = 12
	RemovalPending   = 13
	RemovalFailed    = 14
)

func (r RemovalRequest) Valid() bool {
	if len(r.Product) != 38 || r.Product[0] != '{' || r.Product[37] != '}' ||
		r.Scope != "user" && r.Scope != "machine" || !lowerHex(r.Nonce, 32) || !lowerHex(r.InstallID, 64) {
		return false
	}
	if _, err := windows.GUIDFromString(r.Product); err != nil {
		return false
	}
	sid, err := windows.StringToSid(r.UserSID)
	return err == nil && sid.String() == r.UserSID
}

var getMsiProductInfo = windows.NewLazySystemDLL("msi.dll").NewProc("MsiGetProductInfoExW")

func (r RemovalRequest) registered() bool {
	product, _ := windows.UTF16PtrFromString(r.Product)
	attribute, _ := windows.UTF16PtrFromString("InstallLocation")
	var sid *uint16
	contexts := []uintptr{4}
	if r.Scope == "user" {
		sid, _ = windows.UTF16PtrFromString(r.UserSID)
		contexts = []uintptr{1, 2}
	}
	var path [1024]uint16
	for _, c := range contexts {
		size := uint32(len(path))
		code, _, _ := getMsiProductInfo.Call(uintptr(unsafe.Pointer(product)), uintptr(unsafe.Pointer(sid)), c,
			uintptr(unsafe.Pointer(attribute)), uintptr(unsafe.Pointer(&path[0])), uintptr(unsafe.Pointer(&size)))
		if code != 0 || size == 0 || size >= uint32(len(path)) {
			continue
		}
		root := windows.UTF16ToString(path[:size])
		if !filepath.IsAbs(root) {
			return false
		}
		id, err := InstallationID(root)
		return err == nil && id == r.InstallID
	}
	return false
}

func (r RemovalRequest) relation(current *record) int {
	if current == nil || current.Phase == released && current.Confirmed {
		return RemovalUnowned
	}
	if r.Scope == "user" && current.OwnerSID != r.UserSID {
		return RemovalElsewhere
	}
	// The registered payload directory can be missing after accidental removal.
	// Only an absent receipt or an independently established different user
	// permits cleanup in this case. A matching owner may still need recovery.
	if r.InstallID == strings.Repeat("0", 64) {
		return RemovalPending
	}
	if current.InstallID != r.InstallID {
		return RemovalElsewhere
	}
	if current.Phase == claimed && current.Confirmed || current.Phase == pending && current.Removal && current.Prior != nil {
		return RemovalOK
	}
	return RemovalPending
}

// InstallerRemoval is also used by the original user's one-consent broker. A
// prepared removal retains the original receipt until Windows Installer commits.
func InstallerRemoval(ctx context.Context, action string, r RemovalRequest) int {
	if !r.Valid() || (action != "inspect" && action != "prepare" && action != "commit" && action != "rollback" && action != "cleanup") {
		return RemovalFailed
	}
	if action == "inspect" {
		current, err := readReceipt()
		if err != nil {
			return RemovalPending
		}
		status := r.relation(current)
		if status == RemovalOK && !r.registered() {
			return RemovalPending
		}
		return status
	}
	if !windows.GetCurrentProcessToken().IsElevated() {
		return RemovalFailed
	}
	h, err := acquireGuard()
	if err != nil {
		return RemovalPending
	}
	defer windows.CloseHandle(h)
	j, err := openJournal(registry.SET_VALUE, false)
	if errors.Is(err, windows.ERROR_FILE_NOT_FOUND) {
		return RemovalUnowned
	}
	if err != nil {
		return RemovalPending
	}
	defer j.key.Close()
	current, err := j.read()
	if err != nil {
		return RemovalPending
	}
	status := r.relation(current)
	ownCommit := current.sealedRemoval() && current.Request == r.Nonce && current.InstallID == r.InstallID &&
		(r.Scope == "machine" || current.OwnerSID == r.UserSID)
	if action == "cleanup" {
		if !ownCommit {
			if status == RemovalOK {
				return RemovalPending
			}
			return status
		}
		return performRemoval(ctx, transaction{store: j}, action, r.Nonce, current)
	}
	if status != RemovalOK && !(ownCommit && (action == "commit" || action == "rollback")) {
		return status
	}
	if action == "prepare" && !r.registered() {
		return RemovalPending
	}
	if action == "rollback" && current.Phase == claimed && current.Confirmed {
		// The MSI registers compensation before prepare. A rejected prepare
		// may never have written a pending machine change.
		return RemovalOK
	}
	if !ownCommit && action != "prepare" && (!current.Removal || current.Phase != pending || current.Request != r.Nonce) {
		return RemovalPending
	}
	svc, err := openInbox(nil, true)
	if err != nil {
		return RemovalPending
	}
	defer svc.close()
	bounded, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()
	tx := transaction{store: j, service: svc, peer: installerStep(func(ctx context.Context, step string) error {
		switch step {
		case "pipe-off", "undo-pipe-off", "undo-save", "save", "rollback", "absent", "start", "automatic":
			return ctx.Err()
		default:
			return errParticipant
		}
	})}
	return performRemoval(bounded, tx, action, r.Nonce, current)
}

func performRemoval(ctx context.Context, tx transaction, action, nonce string, current *record) int {
	if action == "cleanup" {
		if !current.sealedRemoval() || current.Request != nonce || tx.write(nil) != nil {
			return RemovalPending
		}
		return RemovalOK
	}
	if action == "rollback" {
		if current.sealedRemoval() {
			undo := *current
			undo.Phase, undo.Confirmed, undo.PipeRequested = pending, false, true
			if tx.write(&undo) != nil {
				return RemovalPending
			}
			current = &undo
		}
		if tx.recover(ctx, current, "restored") == "restored" {
			return RemovalOK
		}
		return RemovalPending
	}
	if action == "commit" {
		if current.Next != nil || tx.verify(ctx, restore, current.target()) != nil {
			return RemovalPending
		}
		if !current.sealedRemoval() {
			complete := *current
			complete.Phase, complete.Confirmed, complete.PipeRequested = released, true, false
			if tx.write(&complete) != nil {
				return RemovalPending
			}
		}
		if !current.target().Exists {
			return RemovalAbsent
		}
		return RemovalOK
	}
	if current.Phase == pending {
		// Windows Installer serializes deferred transactions. An abandoned prior
		// removal is reconciled from its protected snapshot before the retry.
		if current.Request == nonce && current.Next == nil && tx.verify(ctx, restore, current.target()) == nil {
			if !current.target().Exists {
				return RemovalAbsent
			}
			return RemovalOK
		}
		if tx.recover(ctx, current, "restored") != "restored" {
			return RemovalPending
		}
		current = current.Prior
	}
	before, err := tx.service.read(ctx)
	if err != nil || !before.valid() || before.Exists && before != current.Current {
		return RemovalPending
	}
	pipe, err := tx.service.pipe()
	if err != nil || pipe != noPipe {
		return RemovalPending
	}
	state := &record{binding: current.binding, Version: 1, Phase: pending, Action: restore, Removal: true,
		Request: nonce, Before: before, Current: before, Prior: current, PipeBefore: noPipe}
	if tx.write(state) != nil {
		return RemovalPending
	}
	if err := tx.forward(ctx, state); err != nil {
		if !errors.Is(err, errJournal) && tx.rollback(state, "restored") == "restored" {
			return RemovalFailed
		}
		return RemovalPending
	}
	if !before.Exists {
		return RemovalAbsent
	}
	return RemovalOK
}
