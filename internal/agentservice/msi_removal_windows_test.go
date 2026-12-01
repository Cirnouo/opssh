package agentservice

import (
	"context"
	"strings"
	"testing"
)

func TestInstallerRemovalBinding(t *testing.T) {
	req := RemovalRequest{"{80511374-3BD1-44D1-A4CA-33F49BED10BF}", "user", owner.OwnerSID, second, owner.InstallID}
	if !req.Valid() {
		t.Fatal("generated MSI request rejected")
	}
	claim := &record{binding: owner, Phase: claimed, Confirmed: true}
	expect(t, req.relation(nil), RemovalUnowned)
	expect(t, req.relation(claim), RemovalOK)
	missing := req
	missing.InstallID = strings.Repeat("0", 64)
	expect(t, missing.relation(nil), RemovalUnowned)
	expect(t, missing.relation(claim), RemovalPending)
	missing.UserSID = "S-1-5-21-100-200-300-1001"
	expect(t, missing.relation(claim), RemovalElsewhere)
	other := req
	other.UserSID = "S-1-5-21-100-200-300-1001"
	expect(t, other.relation(claim), RemovalElsewhere)
	other.Scope = "machine"
	expect(t, other.relation(claim), RemovalOK)
	other.InstallID = strings.Repeat("d", 64)
	expect(t, other.relation(claim), RemovalElsewhere)
	claim.Confirmed = false
	expect(t, req.relation(claim), RemovalPending)
	for _, change := range []func(*RemovalRequest){
		func(r *RemovalRequest) { r.Product = "example" },
		func(r *RemovalRequest) { r.Nonce = "" },
		func(r *RemovalRequest) { r.UserSID = "user" },
		func(r *RemovalRequest) { r.Scope = "both" },
	} {
		bad := req
		change(&bad)
		expect(t, bad.Valid(), false)
	}
}

func TestInstallerRemovalCommitOrRollback(t *testing.T) {
	ctx := context.Background()
	for _, stage := range []string{"cleanup", "rollback", "rollback-after-commit"} {
		t.Run(stage, func(t *testing.T) {
			tx, j, m, p := fixture(running, inboxPipe)
			p.desired = true
			expect(t, tx.run(ctx, owner, first, enable, false), "done")
			before, _ := j.read()
			m.owner = noPipe // the original tray and its supervised core exited
			expect(t, performRemoval(ctx, tx, "prepare", second, j.record), RemovalOK)
			expect(t, j.record.Prior, before)
			expect(t, j.record.Removal, true)
			moves := len(m.moves)
			expect(t, performRemoval(ctx, tx, "prepare", second, j.record), RemovalOK)
			expect(t, len(m.moves), moves)
			if stage != "rollback" {
				expect(t, performRemoval(ctx, tx, "commit", second, j.record), RemovalOK)
				expect(t, j.record.valid(), true)
				expect(t, j.record.Prior, before)
				expect(t, performRemoval(ctx, tx, "commit", second, j.record), RemovalOK)
				expect(t, len(m.moves), moves)
			}
			if stage != "cleanup" {
				expect(t, performRemoval(ctx, tx, "rollback", second, j.record), RemovalOK)
				expect(t, j.record, before)
				expect(t, m.state, disabled)
			} else {
				expect(t, performRemoval(ctx, tx, "cleanup", first, j.record), RemovalPending)
				expect(t, performRemoval(ctx, tx, "cleanup", second, j.record), RemovalOK)
				expect(t, j.record, (*record)(nil))
				expect(t, m.owner, inboxPipe)
			}
		})
	}
}

func TestInstallerRemovalChecksPipeAndMissingService(t *testing.T) {
	ctx := context.Background()
	tx, j, m, p := fixture(running, inboxPipe)
	p.desired = true
	expect(t, tx.run(ctx, owner, first, enable, false), "done")
	claim, _ := j.read()
	m.owner = otherPipe
	expect(t, performRemoval(ctx, tx, "prepare", second, j.record), RemovalPending)
	expect(t, j.record, claim)
	m.state, m.owner = snapshot{}, noPipe
	expect(t, performRemoval(ctx, tx, "prepare", second, j.record), RemovalAbsent)
	expect(t, performRemoval(ctx, tx, "commit", second, j.record), RemovalAbsent)
	expect(t, j.record.valid(), true)
	expect(t, performRemoval(ctx, tx, "cleanup", second, j.record), RemovalOK)
	expect(t, j.record, (*record)(nil))
}
