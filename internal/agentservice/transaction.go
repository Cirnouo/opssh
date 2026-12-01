// Package agentservice implements the short-lived Windows inbox SSH service transaction.
package agentservice

import (
	"context"
	"errors"
	"time"
)

const (
	enable      = "enable"
	restore     = "restore"
	abortEnable = "abort-enable"
	pending     = "pending"
	claimed     = "claimed"
	released    = "released"
	maxRecord   = 4096
)

type binding struct {
	OwnerSID  string `json:"ownerSid"`
	InstallID string `json:"installId"`
}

type snapshot struct {
	Exists  bool   `json:"exists"`
	Start   uint32 `json:"start"`
	Delayed bool   `json:"delayed"`
	Running bool   `json:"running"`
}

func (s snapshot) valid() bool {
	if !s.Exists {
		return s == (snapshot{})
	}
	return s.Start >= 2 && s.Start <= 4
}

// A pending next state is flushed before the corresponding SCM operation. A
// single stable receipt is enough to undo the ownership change on rollback.
type record struct {
	Version int    `json:"version"`
	Phase   string `json:"phase"`
	Request string `json:"request"`
	binding
	Action        string    `json:"action"`
	Removal       bool      `json:"removal,omitempty"`
	Before        snapshot  `json:"before"`
	Current       snapshot  `json:"current"`
	Next          *snapshot `json:"next,omitempty"`
	PipeBefore    pipeOwner `json:"pipeBefore"`
	PipeRequested bool      `json:"pipeRequested,omitempty"`
	Prior         *record   `json:"prior,omitempty"`
	Confirmed     bool      `json:"confirmed,omitempty"`
}

func lowerHex(s string, n int) bool {
	if len(s) != n {
		return false
	}
	for _, c := range s {
		if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f') {
			return false
		}
	}
	return true
}

func (r *record) valid() bool {
	if r == nil || r.Version != 1 || !lowerHex(r.Request, 32) || !lowerHex(r.InstallID, 64) ||
		len(r.OwnerSID) < 5 || len(r.OwnerSID) > 184 || !r.Before.valid() || !r.Current.valid() ||
		r.Current.Exists != r.Before.Exists || r.PipeBefore > trayCorePipe || (r.Action != enable && r.Action != restore) ||
		(r.Removal && r.Action != restore) {
		return false
	}
	if r.Action == enable && r.Before.Exists && (r.Before.Start == 2) != r.Before.Running {
		return false
	}
	switch r.Phase {
	case pending:
		if r.Next != nil {
			step, _ := nextState(r.Current, *r.Next)
			if !r.Next.valid() || !r.Current.Exists || step != *r.Next || step == r.Current {
				return false
			}
		}
		p := r.Prior
		return !r.Confirmed && (p == nil || p.Phase == claimed && p.Confirmed && p.binding == r.binding &&
			p.Request != r.Request && p.Prior == nil && p.valid())
	case claimed, released:
		p := r.Prior
		keepsRemoval := r.sealedRemoval() && r.PipeBefore == noPipe && p.Phase == claimed &&
			p.Confirmed && p.binding == r.binding && p.Request != r.Request && p.Prior == nil && p.valid()
		return (r.Phase == claimed) == (r.Action == enable) && r.Current == r.target() &&
			r.Next == nil && (p == nil || keepsRemoval) && !r.PipeRequested
	default:
		return false
	}
}

// Windows Installer can still ask for compensation if the checked commit reply
// is lost. The confirmed release grants no ownership to the uninstalled tray.
func (r *record) sealedRemoval() bool {
	return r != nil && r.Phase == released && r.Removal && r.Confirmed && r.Prior != nil
}

func (r *record) target() snapshot {
	s := r.Before
	if s.Exists {
		switch r.Action {
		case enable:
			if s.Start == 2 && s.Running {
				s.Start, s.Delayed, s.Running = 4, false, false
			}
		case restore:
			s.Start, s.Delayed, s.Running = 2, false, true
		}
	}
	return s
}

type journal interface {
	read() (*record, error)
	write(*record) error // nil removes the receipt
}

type pipeOwner uint8

const (
	noPipe pipeOwner = iota
	inboxPipe
	trayCorePipe
	otherPipe
)

type machine interface {
	// read waits for a stable state and revalidates the inbox image.
	read(context.Context) (snapshot, error)
	pipe() (pipeOwner, error)
	apply(context.Context, snapshot, snapshot) error
}

var errUnsettled = errors.New("service outcome requires reconciliation")
var errParticipant = errors.New("transaction participant unavailable")
var errJournal = errors.New("recovery journal unavailable")

type participant interface {
	event(context.Context, string) error
	call(context.Context, string) error
}

type transaction struct {
	store   journal
	service machine
	peer    participant
}

func (t transaction) write(r *record) error {
	if t.store.write(r) != nil {
		return errJournal
	}
	return nil
}

func (t transaction) run(ctx context.Context, owner binding, request, action string, removal bool) string {
	if !lowerHex(request, 32) || (action != enable && action != restore && action != abortEnable) || removal && action != restore {
		return "failed"
	}
	old, err := t.store.read()
	if err != nil {
		return pending
	}
	if action == abortEnable {
		return t.abortEnable(ctx, owner, request, old)
	}
	if old != nil {
		if !old.valid() {
			return pending
		}
		if old.binding != owner && !(old.Phase == released && old.Confirmed) {
			return "busy"
		}
		if old.Request == request {
			if old.binding != owner || old.Action != action || old.Removal != removal {
				return pending
			}
			if old.Phase == pending {
				return t.recover(ctx, old, "failed")
			}
			return t.replay(ctx, old)
		}
		if !old.Confirmed {
			return pending
		}
		if old.Phase == released {
			// Its participant already persisted the terminal outcome. A missed
			// cleanup leaves no claim to inherit or restore on rollback.
			old = nil
		}
	}
	if removal && (old == nil || old.Phase != claimed || old.binding != owner) {
		return "unowned"
	}
	before, err := t.service.read(ctx)
	if err != nil || !before.valid() {
		return pending
	}
	pipe, err := t.service.pipe()
	if err != nil || pipe == otherPipe {
		return "occupied"
	}
	owns := old != nil && old.Phase == claimed && old.binding == owner
	if owns && old.Current != before && !(action == restore && !before.Exists) {
		return pending
	}
	if action == enable {
		if before.Exists && before.Start == 2 && !before.Running {
			return "stopped-auto"
		}
		if before.Running && (before.Start != 2 || pipe != inboxPipe) || pipe == inboxPipe && !before.Running {
			return "occupied"
		}
	} else if !owns && pipe != trayCorePipe {
		// An explicit legacy restore needs positive evidence that the bound
		// tray's core owns this selection. A user preference is insufficient.
		return pending
	}
	r := &record{Version: 1, Phase: pending, Request: request, binding: owner, Action: action,
		Before: before, Current: before, PipeBefore: pipe, Prior: old, Removal: removal}
	if ctx.Err() != nil {
		return "canceled"
	}
	if t.write(r) != nil {
		return pending
	}
	err = t.forward(ctx, r)
	if err != nil {
		if errors.Is(err, errJournal) {
			return pending
		}
		outcome := "failed"
		if errors.Is(err, context.Canceled) || errors.Is(err, context.DeadlineExceeded) || ctx.Err() != nil {
			outcome = "canceled"
		}
		return t.rollback(r, outcome)
	}
	if ctx.Err() != nil {
		return t.rollback(r, "canceled")
	}
	return t.finish(r)
}

// A lost startup registration can no longer support a pending enable. Only
// compensate the exact protected request. Never begin a new takeover here.
func (t transaction) abortEnable(ctx context.Context, owner binding, request string, old *record) string {
	if old == nil {
		return "restored"
	}
	if !old.valid() || old.binding != owner || old.Request != request || old.Action != enable {
		return pending
	}
	if old.Phase == claimed {
		actual, err := t.service.read(ctx)
		if err != nil || actual != old.Current {
			return pending
		}
		old.Phase, old.Confirmed, old.PipeRequested = pending, false, true
		if t.write(old) != nil {
			return pending
		}
	}
	return t.recover(ctx, old, "restored")
}

func (t transaction) forward(ctx context.Context, r *record) error {
	target := r.target()
	if r.Action == enable {
		if err := t.move(ctx, r, target, true); err != nil {
			return err
		}
		if !target.Exists {
			if err := t.peer.event(ctx, "absent"); err != nil {
				return err
			}
		}
	}
	r.PipeRequested = true
	if err := t.write(r); err != nil {
		return err
	}
	if err := t.bindPipe(ctx, r.Action); err != nil {
		return err
	}
	if r.Action == restore {
		if !target.Exists {
			if err := t.peer.event(ctx, "absent"); err != nil {
				return err
			}
		}
		if err := t.move(ctx, r, target, true); err != nil {
			return err
		}
	}
	if err := t.verify(ctx, r.Action, target); err != nil {
		return err
	}
	if err := t.peer.call(ctx, "save"); err != nil {
		return err
	}
	return t.verify(ctx, r.Action, target)
}

func (t transaction) bindPipe(ctx context.Context, action string) error {
	if action == enable {
		return t.peer.call(ctx, "pipe-on")
	}
	return t.peer.call(ctx, "pipe-off")
}

func (t transaction) verify(ctx context.Context, action string, expected snapshot) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	now, err := t.service.read(ctx)
	if err != nil || now != expected {
		return errUnsettled
	}
	want := noPipe
	if action == enable {
		want = trayCorePipe
	} else if now.Running {
		want = inboxPipe
	}
	return t.verifyPipe(ctx, want)
}

func (t transaction) verifyPipe(ctx context.Context, want pipeOwner) error {
	// SCM_RUNNING can precede publication of the service's first pipe.
	wait, cancel := context.WithTimeout(ctx, 3*time.Second)
	defer cancel()
	for {
		got, err := t.service.pipe()
		if err != nil {
			return errUnsettled
		}
		if got == want {
			return nil
		}
		if want != inboxPipe || got != noPipe {
			return errUnsettled
		}
		timer := time.NewTimer(100 * time.Millisecond)
		select {
		case <-wait.Done():
			timer.Stop()
			return errUnsettled
		case <-timer.C:
		}
	}
}

func (t transaction) replay(ctx context.Context, r *record) string {
	if r.Phase == released && r.Confirmed {
		// The old tray has durably recorded the release. It can retire its
		// intent even if the service or listener subsequently changed.
		return t.complete(r)
	}
	now, err := t.service.read(ctx)
	if err != nil || now != r.Current {
		return pending
	}
	pipe, err := t.service.pipe()
	if err != nil || pipe == otherPipe || r.Action == enable && pipe == inboxPipe {
		return pending
	}
	if t.bindPipe(ctx, r.Action) != nil || t.verify(ctx, r.Action, r.Current) != nil || t.peer.call(ctx, "save") != nil {
		return pending
	}
	return t.confirm(r)
}

func (t transaction) finish(r *record) string {
	settled := *r
	settled.Prior, settled.Next, settled.PipeRequested = nil, nil, false
	settled.Phase = released
	if r.Action == enable {
		settled.Phase = claimed
		if r.Prior != nil && r.Prior.Phase == claimed {
			settled.Before = r.Prior.Before
		}
	}
	if t.write(&settled) != nil {
		return pending
	}
	return t.confirm(&settled)
}

func (t transaction) confirm(r *record) string {
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	// Until this callback has durably recorded the specific terminal outcome
	// in the bound participant, another request cannot consume its receipt.
	if t.verify(ctx, r.Action, r.Current) != nil || t.peer.call(ctx, "confirm") != nil ||
		t.verify(ctx, r.Action, r.Current) != nil {
		return pending
	}
	if !r.Confirmed {
		r.Confirmed = true
		if t.write(r) != nil {
			return pending
		}
	}
	return t.complete(r)
}

func (t transaction) complete(r *record) string {
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	if t.peer.call(ctx, "done") != nil {
		return pending
	}
	if r.Phase == released {
		_ = t.write(nil)
	}
	return "done"
}

// On a new, bound request, settle a start/stop whose write-ahead checkpoint
// outlived the helper. SCM accepts an identical direction even when the old
// helper never reached the call. Observe its result before issuing the inverse.
func (t transaction) recover(ctx context.Context, r *record, outcome string) string {
	if r.Next != nil && r.Next.Running != r.Current.Running {
		actual, err := t.service.read(ctx)
		if err != nil || actual != r.Current && actual != *r.Next {
			return pending
		}
		if actual == r.Current {
			pipe, err := t.service.pipe()
			if err != nil || pipe != noPipe && (r.Next.Running || pipe != inboxPipe) {
				return pending
			}
			// A concurrent SCM completion may reject a redundant command.
			// Only a verified target state makes compensation possible.
			_ = t.service.apply(ctx, actual, *r.Next)
			if actual, err = t.service.read(ctx); err != nil || actual != *r.Next {
				return pending
			}
		}
	}
	return t.rollback(r, outcome)
}

func (t transaction) rollback(r *record, outcome string) string {
	ctx, cancel := context.WithTimeout(context.Background(), 35*time.Second)
	defer cancel()
	_ = t.peer.event(ctx, "rollback")
	now, err := t.service.read(ctx)
	if err != nil || now != r.Current && (r.Next == nil || now != *r.Next) {
		return pending
	}
	if r.Next != nil && now == r.Current && r.Next.Running != r.Current.Running {
		// The SCM may still finish an accepted start or stop. Its inverse
		// must wait until that transition has been positively observed.
		return pending
	}
	r.Current, r.Next = now, nil
	pipe, err := t.service.pipe()
	if err != nil || pipe == otherPipe {
		return pending
	}
	if t.write(r) != nil {
		return pending
	}
	if pipe == trayCorePipe && r.PipeBefore != trayCorePipe {
		if !r.PipeRequested || r.Action != enable || t.peer.call(ctx, "undo-pipe-off") != nil {
			return pending
		}
	}
	// On disconnect it can still be safe to repair the service. Never
	// start a previously running inbox agent over an unverified listener.
	if t.move(ctx, r, r.Before, false) != nil {
		return pending
	}
	if r.PipeBefore == trayCorePipe {
		// Losing the original tray releases its core's pipe at any point,
		// including before the first forward pipe callback was requested.
		pipe, err = t.service.pipe()
		if err != nil || pipe != trayCorePipe && pipe != noPipe {
			return pending
		}
		if pipe == noPipe && t.peer.call(ctx, "undo-pipe-on") != nil {
			return pending
		}
	}
	if t.peer.call(ctx, "undo-save") != nil {
		return pending
	}
	now, err = t.service.read(ctx)
	if err != nil || now != r.Before || t.verifyPipe(ctx, r.PipeBefore) != nil {
		return pending
	}
	if t.write(r.Prior) != nil {
		return pending
	}
	return outcome
}

// Each step changes exactly one setting on the retained inbox service handle.
func nextState(now, goal snapshot) (snapshot, string) {
	next := now
	switch {
	case now.Running && !goal.Running:
		next.Running = false
		return next, "stop"
	case now.Delayed && !goal.Delayed:
		next.Delayed = false
	case now.Start != goal.Start:
		next.Start = goal.Start
	case now.Delayed != goal.Delayed:
		next.Delayed = goal.Delayed
	case !now.Running && goal.Running:
		next.Running = true
		return next, "start"
	}
	if goal.Start == 4 {
		return next, "disable"
	}
	return next, "automatic"
}

func (t transaction) move(ctx context.Context, r *record, goal snapshot, stages bool) error {
	if r.Current.Exists != goal.Exists {
		return errUnsettled
	}
	lastStage := ""
	for r.Current != goal {
		if err := ctx.Err(); err != nil {
			return err
		}
		actual, err := t.service.read(ctx)
		if err != nil || actual != r.Current {
			return errUnsettled
		}
		next, stage := nextState(r.Current, goal)
		if next.Running && !r.Current.Running {
			pipe, err := t.service.pipe()
			if err != nil || pipe != noPipe {
				return errUnsettled
			}
		}
		if stages && stage != lastStage {
			if err := t.peer.event(ctx, stage); err != nil {
				return err
			}
			lastStage = stage
		}
		r.Next = &next
		if err := t.write(r); err != nil {
			return err
		}
		err = t.service.apply(ctx, r.Current, next)
		if err != nil {
			if !errors.Is(err, errUnsettled) {
				// The call was rejected before the SCM accepted it.
				r.Next = nil
				if err := t.write(r); err != nil {
					return err
				}
			}
			return err
		}
		r.Current, r.Next = next, nil
		if err := t.write(r); err != nil {
			return err
		}
	}
	return nil
}
