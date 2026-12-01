package agentservice

import (
	"context"
	"encoding/json"
	"errors"
	"reflect"
	"strings"
	"testing"
)

var owner = binding{"S-1-5-21-100-200-300-1000", strings.Repeat("a", 64)}
var first = strings.Repeat("1", 32)
var second = strings.Repeat("2", 32)
var third = strings.Repeat("3", 32)
var running = snapshot{Exists: true, Start: 2, Delayed: true, Running: true}
var disabled = snapshot{Exists: true, Start: 4}

type memoryJournal struct {
	record      *record
	writes      int
	failConfirm bool
	failClear   bool
}

func (j *memoryJournal) read() (*record, error) {
	if j.record == nil {
		return nil, nil
	}
	b, _ := json.Marshal(j.record)
	var r record
	err := json.Unmarshal(b, &r)
	return &r, err
}
func (j *memoryJournal) write(r *record) error {
	j.writes++
	if r == nil {
		if j.failClear {
			return errJournal
		}
		j.record = nil
		return nil
	}
	if !r.valid() || r.Confirmed && j.failConfirm {
		return errJournal
	}
	data, _ := json.Marshal(r)
	var copy record
	if err := json.Unmarshal(data, &copy); err != nil {
		return err
	}
	j.record = &copy
	return nil
}

type fakeMachine struct {
	state   snapshot
	owner   pipeOwner
	moves   []snapshot
	journal *memoryJournal
	hold    bool
}

func (m *fakeMachine) read(context.Context) (snapshot, error) { return m.state, nil }
func (m *fakeMachine) pipe() (pipeOwner, error)               { return m.owner, nil }
func (m *fakeMachine) apply(ctx context.Context, before, after snapshot) error {
	r := m.journal.record
	if r == nil || r.Phase != pending || r.Current != before || r.Next == nil || *r.Next != after || m.state != before {
		panic("SCM change without a persisted matching before and next checkpoint")
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	m.moves = append(m.moves, after)
	if m.hold {
		return errUnsettled
	}
	m.state = after
	if before.Running && !after.Running && m.owner == inboxPipe {
		m.owner = noPipe
	}
	if !before.Running && after.Running {
		if m.owner != noPipe {
			panic("started over another owner")
		}
		m.owner = inboxPipe
	}
	return nil
}

type fakePeer struct {
	service        *fakeMachine
	events         []string
	fail           string
	displace       bool
	original       bool
	desired        bool
	selection      bool
	committed      bool
	driftOnConfirm bool
}

func (p *fakePeer) event(_ context.Context, name string) error {
	p.events = append(p.events, name)
	return nil
}
func (p *fakePeer) call(ctx context.Context, name string) error {
	if err := p.event(ctx, name); err != nil {
		return err
	}
	if name == p.fail {
		return errors.New("fixture failure")
	}
	switch name {
	case "pipe-on", "undo-pipe-on":
		if p.displace {
			p.service.owner = otherPipe
		}
		if p.service.owner != noPipe && p.service.owner != trayCorePipe {
			return errParticipant
		}
		p.service.owner = trayCorePipe
	case "pipe-off", "undo-pipe-off":
		if p.service.owner == trayCorePipe {
			p.service.owner = noPipe
		}
	case "save":
		p.selection = p.desired
	case "undo-save":
		p.selection = p.original
	case "confirm":
		if r := p.service.journal.record; r == nil || r.Phase == pending {
			panic("participant received terminal confirmation before the machine receipt")
		}
		p.committed = true
		if p.driftOnConfirm {
			p.service.state.Start = 3
		}
	case "done":
		if r := p.service.journal.record; !p.committed || r == nil || !r.Confirmed {
			panic("participant retired its intent before durable machine confirmation")
		}
	}
	return nil
}

func fixture(state snapshot, pipe pipeOwner) (transaction, *memoryJournal, *fakeMachine, *fakePeer) {
	j := new(memoryJournal)
	m := &fakeMachine{state: state, owner: pipe, journal: j}
	p := &fakePeer{service: m, original: pipe == trayCorePipe}
	return transaction{j, m, p}, j, m, p
}
func expect(t *testing.T, got, want any) {
	t.Helper()
	if !reflect.DeepEqual(got, want) {
		t.Fatalf("got %v, want %v", got, want)
	}
}

func TestClaimRestoreAndConfirm(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	p.desired = true
	ctx := context.Background()
	expect(t, tx.run(ctx, owner, first, enable, false), "done")
	expect(t, p.events, []string{"stop", "disable", "pipe-on", "save", "confirm", "done"})
	expect(t, m.state, disabled)
	expect(t, p.selection, true)
	expect(t, j.record.Phase, claimed)
	expect(t, j.record.Before, running)
	expect(t, j.record.Current, disabled)
	p.events = nil
	p.original = true
	p.desired = false
	p.fail = "confirm"
	expect(t, tx.run(ctx, owner, second, restore, false), pending)
	expect(t, p.events, []string{"pipe-off", "automatic", "start", "save", "confirm"})
	expect(t, m.state, snapshot{Exists: true, Start: 2, Running: true})
	expect(t, j.record.Phase, released)
	count := len(m.moves)
	p.events = nil
	p.fail = ""
	expect(t, tx.run(ctx, owner, second, restore, false), "done")
	expect(t, p.events, []string{"pipe-off", "save", "confirm", "done"})
	expect(t, len(m.moves), count)
	expect(t, j.record, (*record)(nil))
	p.events = nil
	p.original = false
	p.desired = true
	expect(t, tx.run(ctx, owner, third, enable, false), "done")
	expect(t, j.record.Request, third)
}

func TestLostEnableReceiptRestoresOnlyOriginalCore(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	ctx := context.Background()
	p.desired = true
	p.fail = "confirm"
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, j.record.Phase, claimed)
	m.owner = noPipe // original tray exited; its supervised core released the pipe
	p.events = nil
	p.fail = ""
	n := len(m.moves)
	expect(t, tx.run(ctx, owner, first, enable, false), "done")
	expect(t, p.events, []string{"pipe-on", "save", "confirm", "done"})
	expect(t, len(m.moves), n)
	m.owner = otherPipe
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, m.owner, otherPipe)
}

func TestRestartBeforeFirstPipeCallbackRestoresRecordedOwner(t *testing.T) {
	for _, before := range []pipeOwner{noPipe, trayCorePipe} {
		tx, j, m, p := fixture(disabled, before)
		// The original tray exited after preparation, before requesting a
		// pipe change. Its replacement starts on its dedicated endpoint.
		r := &record{Version: 1, Phase: pending, Request: first, binding: owner, Action: restore,
			Before: disabled, Current: disabled, PipeBefore: before}
		if err := j.write(r); err != nil {
			t.Fatal(err)
		}
		p.original = before != trayCorePipe // user data is not evidence of pipe ownership
		m.owner = otherPipe
		expect(t, tx.run(context.Background(), owner, first, restore, false), pending)
		expect(t, p.events, []string{"rollback"})
		expect(t, m.owner, otherPipe)
		expect(t, j.record, r)
		m.owner = noPipe
		p.events = nil
		expect(t, tx.run(context.Background(), owner, first, restore, false), "failed")
		want := []string{"rollback", "undo-save"}
		if before == trayCorePipe {
			want = []string{"rollback", "undo-pipe-on", "undo-save"}
		}
		expect(t, p.events, want)
		expect(t, m.owner, before)
		expect(t, len(m.moves), 0)
		expect(t, j.record, (*record)(nil))
	}
}

func TestTerminalReceiptCannotBeSupersededBeforeConfirmation(t *testing.T) {
	for _, action := range []string{enable, restore} {
		t.Run(action, func(t *testing.T) {
			tx, j, m, p := fixture(disabled, trayCorePipe)
			ctx := context.Background()
			p.fail = "confirm" // original tray cannot persist the terminal outcome
			expect(t, tx.run(ctx, owner, first, action, false), pending)
			receipt, err := j.read()
			if err != nil || receipt == nil || receipt.Confirmed || receipt.Phase == pending || p.committed {
				t.Fatal("expected unconfirmed terminal receipt")
			}
			moves, writes := len(m.moves), j.writes
			p.events = nil
			other := owner
			other.InstallID = strings.Repeat("b", 64)
			expect(t, tx.run(ctx, other, second, enable, false), "busy")
			expect(t, tx.run(ctx, other, first, action, false), "busy")
			expect(t, tx.run(ctx, owner, second, enable, false), pending)
			expect(t, j.writes, writes)
			expect(t, j.record, receipt)
			expect(t, len(m.moves), moves)
			expect(t, len(p.events), 0)

			p.fail = ""
			j.failConfirm = true // tray confirmed, trusted confirmation write failed
			expect(t, tx.run(ctx, owner, first, action, false), pending)
			expect(t, p.committed, true)
			expect(t, j.record, receipt)
			expect(t, tx.run(ctx, other, second, enable, false), "busy")
			j.failConfirm = false
			expect(t, tx.run(ctx, owner, first, action, false), "done")
			expect(t, len(m.moves), moves)
		})
	}
}

func TestConfirmedReleaseCanBeRetiredAfterLostDoneOrFailedCleanup(t *testing.T) {
	tx, j, m, p := fixture(disabled, trayCorePipe)
	ctx := context.Background()
	p.fail = "done" // local committed marker survives a missing final message
	expect(t, tx.run(ctx, owner, first, restore, false), pending)
	expect(t, p.committed, true)
	expect(t, j.record.Phase, released)
	expect(t, j.record.Confirmed, true)

	moves := len(m.moves)
	m.owner = otherPipe
	p.fail = ""
	p.events = nil
	j.failClear = true
	expect(t, tx.run(ctx, owner, first, restore, false), "done")
	expect(t, p.events, []string{"done"})
	expect(t, len(m.moves), moves)
	expect(t, m.owner, otherPipe)
	expect(t, j.record.Confirmed, true)

	m.owner = inboxPipe
	nextOwner := owner
	nextOwner.OwnerSID = "S-1-5-21-900-800-700-1000"
	expect(t, tx.run(ctx, nextOwner, second, enable, false), "done")
	expect(t, j.record.Phase, claimed)
	expect(t, j.record.binding, nextOwner)
	expect(t, j.record.Request, second)
	expect(t, tx.run(ctx, owner, first, restore, false), "busy")
}

func TestServiceDriftDuringTerminalConfirmationPreservesRecovery(t *testing.T) {
	tx, j, m, p := fixture(disabled, trayCorePipe)
	p.driftOnConfirm = true
	ctx := context.Background()
	expect(t, tx.run(ctx, owner, first, restore, false), pending)
	expect(t, p.committed, true)
	expect(t, j.record.Confirmed, false)
	expect(t, m.state.Start, uint32(3))
	moves := len(m.moves)
	expect(t, tx.run(ctx, owner, first, restore, false), pending)
	expect(t, len(m.moves), moves)
	p.driftOnConfirm = false
	m.state = j.record.Current
	expect(t, tx.run(ctx, owner, first, restore, false), "done")
	expect(t, len(m.moves), moves)
}

func TestFailedSaveRestoresExactServiceAndSelection(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	p.fail = "save"
	p.desired = true
	expect(t, tx.run(context.Background(), owner, first, enable, false), "failed")
	expect(t, p.events, []string{"stop", "disable", "pipe-on", "save", "rollback", "undo-pipe-off", "undo-save"})
	expect(t, j.record, (*record)(nil))
	expect(t, m.state, running)
	expect(t, m.owner, inboxPipe)
	expect(t, p.selection, false)
}

func TestRestoreFailureReturnsOwnershipAndReleasePrecedesStart(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	ctx := context.Background()
	p.desired = true
	expect(t, tx.run(ctx, owner, first, enable, false), "done")
	prev, _ := j.read()
	p.original = true
	p.desired = false
	p.events = nil
	p.fail = "save"
	expect(t, tx.run(ctx, owner, second, restore, false), "failed")
	expect(t, m.state, disabled)
	expect(t, m.owner, trayCorePipe)
	expect(t, p.selection, true)
	expect(t, j.record, prev)
	expect(t, p.events, []string{"pipe-off", "automatic", "start", "save", "rollback", "undo-pipe-on", "undo-save"})
}

func TestPendingSCMIsNotRacedOrStolen(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	ctx := context.Background()
	m.hold = true
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, j.record.Phase, pending)
	expect(t, len(m.moves), 1)
	expect(t, tx.run(ctx, owner, second, restore, false), pending)
	other := owner
	other.OwnerSID = "S-1-5-21-900-800-700-1000"
	expect(t, tx.run(ctx, other, first, enable, false), "busy")
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, len(m.moves), 2)
	expect(t, m.moves[1], m.moves[0]) // a retry can only repeat the pending direction
	m.hold = false
	m.state = *j.record.Next
	m.owner = noPipe
	p.events = nil
	expect(t, tx.run(ctx, owner, first, enable, false), "failed")
	expect(t, j.record, (*record)(nil))
	expect(t, m.state, running)
	expect(t, m.owner, inboxPipe)
	expect(t, p.events, []string{"rollback", "undo-save"})
}

func TestRecoverCheckpointBeforeSCMReceivedStop(t *testing.T) {
	tx, j, m, _ := fixture(running, inboxPipe)
	next := running
	next.Running = false
	r := &record{Version: 1, Phase: pending, Request: first, binding: owner, Action: enable,
		Before: running, Current: running, Next: &next, PipeBefore: inboxPipe}
	if err := j.write(r); err != nil {
		t.Fatal(err)
	}
	expect(t, tx.run(context.Background(), owner, first, enable, false), "failed")
	expect(t, m.moves, []snapshot{next, running})
	expect(t, m.owner, inboxPipe)
	expect(t, j.record, (*record)(nil))
}

func TestAbortBoundTakeoverAfterStartupRegistrationChanges(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	ctx := context.Background()
	p.desired = true
	p.fail = "confirm"
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, j.record.Phase, claimed)
	expect(t, tx.run(ctx, owner, second, abortEnable, false), pending)
	expect(t, m.owner, trayCorePipe)
	p.fail = ""
	expect(t, tx.run(ctx, owner, first, abortEnable, false), "restored")
	expect(t, m.state, running)
	expect(t, m.owner, inboxPipe)
	expect(t, j.record, (*record)(nil))
	expect(t, tx.run(ctx, owner, first, abortEnable, false), "restored")
}

func TestPipeConflictAndUnrelatedServiceDriftPreserveRecovery(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	ctx := context.Background()
	p.displace = true
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, m.owner, otherPipe)
	expect(t, j.record.Phase, pending)
	m.state.Start = 3 // external service manager changed this outside the transaction
	m.owner = noPipe
	n := len(m.moves)
	expect(t, tx.run(ctx, owner, first, enable, false), pending)
	expect(t, len(m.moves), n)
	m.state = j.record.Current
	expect(t, tx.run(ctx, owner, first, enable, false), "failed")
	expect(t, m.state, running)
}

func TestPreflightIsSideEffectFree(t *testing.T) {
	for _, c := range []struct {
		name     string
		s        snapshot
		p        pipeOwner
		op, want string
	}{
		{"manual running", snapshot{Exists: true, Start: 3, Running: true}, inboxPipe, enable, "occupied"},
		{"other listener", disabled, otherPipe, enable, "occupied"},
		{"stopped automatic", snapshot{Exists: true, Start: 2}, noPipe, enable, "stopped-auto"},
		{"unproven legacy", disabled, noPipe, restore, pending},
	} {
		t.Run(c.name, func(t *testing.T) {
			tx, j, m, _ := fixture(c.s, c.p)
			expect(t, tx.run(context.Background(), owner, first, c.op, false), c.want)
			expect(t, j.writes, 0)
			expect(t, len(m.moves), 0)
		})
	}
}

func TestProtectedOwnershipAndTrustedRemoval(t *testing.T) {
	ctx := context.Background()
	tx, j, m, p := fixture(disabled, trayCorePipe)
	expect(t, tx.run(ctx, owner, first, restore, true), "unowned")
	expect(t, j.writes, 0)
	// Legacy stable preferences can be repaired only by explicit consent and
	// a positively verified core owning this installation's alias.
	p.original = true
	expect(t, tx.run(ctx, owner, first, restore, false), "done")
	p.desired = true
	p.original = false
	expect(t, tx.run(ctx, owner, second, enable, false), "done")
	different := owner
	different.InstallID = strings.Repeat("b", 64)
	expect(t, tx.run(ctx, different, third, restore, true), "busy")
	m.owner = noPipe
	p.desired = false
	p.original = true
	expect(t, tx.run(ctx, owner, third, restore, true), "done")
	expect(t, j.record, (*record)(nil))
}

func TestRemovedInboxServiceCanReleaseClaim(t *testing.T) {
	tx, j, m, p := fixture(running, inboxPipe)
	ctx := context.Background()
	p.desired = true
	expect(t, tx.run(ctx, owner, first, enable, false), "done")
	m.state = snapshot{}
	p.events = nil
	p.desired = false
	p.original = true
	expect(t, tx.run(ctx, owner, second, restore, false), "done")
	expect(t, p.events, []string{"pipe-off", "absent", "save", "confirm", "done"})
	expect(t, j.record, (*record)(nil))
}
