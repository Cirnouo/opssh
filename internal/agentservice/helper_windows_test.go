package agentservice

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"path/filepath"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

func TestHelperArgumentsAndFrames(t *testing.T) {
	if nonce, id, ok := arguments([]string{first, "42"}); !ok || id != 42 || nonce != first {
		t.Fatal("valid binding rejected")
	}
	for _, v := range [][]string{{}, {first}, {first, "0"}, {first, "+42"}, {first, "042"}, {first, "4294967296"},
		{strings.Repeat("A", 32), "1"}, {strings.Repeat("z", 32), "1"}, {first, "42", "restore"}, {`\\.\pipe\other`, "42"}} {
		if _, _, ok := arguments(v); ok {
			t.Fatal("invalid helper invocation accepted")
		}
	}
	for _, line := range []string{"ready\n", "ready\r\n"} {
		got, err := readLine(bufio.NewReaderSize(strings.NewReader(line), 64))
		if err != nil || got != "ready" {
			t.Fatal("valid line was rejected")
		}
	}
	for _, line := range []string{"\n", "ready", "a\rb\n", "OK\n", "a\x00b\n", "\xff\n", strings.Repeat("a", 64) + "\n"} {
		if _, err := readLine(bufio.NewReaderSize(strings.NewReader(line), 64)); err == nil {
			t.Fatal("invalid line accepted")
		}
	}
}

func TestRegistryDescriptorRequiresMachineOnlyWriters(t *testing.T) {
	for _, c := range []struct {
		sddl  string
		valid bool
	}{
		{recordSecurity, true},
		{"O:SYD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;AU)", true},
		{"O:AUD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;AU)", false},
		{"O:BAD:(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;AU)", false},
		{"O:BAD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KA;;;AU)", false},
		{"O:BAD:P(A;;KA;;;SY)(A;;KA;;;BA)(A;;KR;;;AU)(A;;KA;;;BU)", false},
	} {
		sd, err := windows.SecurityDescriptorFromString(c.sddl)
		if err != nil {
			t.Fatal("could not construct the fixture descriptor")
		}
		if validDescriptor(sd) != c.valid {
			t.Fatal("unexpected trust decision for fixture descriptor")
		}
	}
}

func TestRegistryReadAcceptsOnlyBoundedBinaryState(t *testing.T) {
	r := record{Version: 1, Phase: claimed, Request: first, binding: owner, Action: enable, Before: running, Current: disabled}
	wire, err := json.Marshal(r)
	if err != nil {
		t.Fatal(err)
	}
	for _, c := range []struct {
		kind uint32
		n    int
		err  error
		want bool
	}{
		{registry.BINARY, len(wire), nil, true},
		{registry.SZ, len(wire), nil, false},
		{registry.EXPAND_SZ, len(wire), nil, false},
		{registry.BINARY, maxRecord + 1, nil, false},
		{registry.BINARY, maxRecord + 1, windows.ERROR_MORE_DATA, false},
		{registry.BINARY, 0, nil, false},
		{registry.BINARY, len(wire), windows.ERROR_ACCESS_DENIED, false},
	} {
		_, err := readValue(func(name string, dst []byte) (int, uint32, error) {
			if name != recordName || len(dst) != maxRecord {
				t.Fatal("registry read selected another value or changed its bound")
			}
			copy(dst, wire)
			return c.n, c.kind, c.err
		})
		if (err == nil) != c.want {
			t.Fatal("incorrect registry type, size or error decision")
		}
	}
}

func TestRecordContractAndBounds(t *testing.T) {
	r := record{Version: 1, Phase: claimed, Request: first, binding: owner, Action: enable, Before: running, Current: disabled}
	raw, err := json.Marshal(r)
	if err != nil {
		t.Fatal("could not encode fixture record")
	}
	parsed, err := decodeRecord(raw)
	if err != nil || parsed.binding != owner {
		t.Fatal("bound claim failed round trip")
	}
	for _, data := range [][]byte{
		{}, bytes.Repeat([]byte{'x'}, maxRecord+1), append(append([]byte{}, raw...), raw...),
		bytes.Replace(raw, []byte(`"version":1`), []byte(`"version":2`), 1),
		bytes.Replace(raw, []byte(`"phase":"claimed"`), []byte(`"phase":"other"`), 1),
		bytes.Replace(raw, []byte(`"version":1`), []byte(`"version":1,"command":"other"`), 1),
		bytes.Replace(raw, []byte(`"version":1`), []byte(`"version":1,"Version":1`), 1),
		bytes.Replace(raw, []byte(`"version":1`), []byte(`"version":0,"version":1`), 1),
		bytes.Replace(raw, []byte(`"running":false`), []byte(`"running":null`), 1),
		bytes.Replace(raw, []byte(`"delayed":false,`), nil, 1),
		bytes.Replace(raw, []byte(`,"pipeBefore":0`), nil, 1),
		bytes.Replace(raw, []byte(owner.OwnerSID), []byte("invalid-owner"), 1),
		bytes.Replace(raw, []byte(`"start":4`), []byte(`"start":3`), 1),
	} {
		if _, err := decodeRecord(data); err == nil {
			t.Fatal("invalid recovery record accepted")
		}
	}
}

func TestInspectionUsesProtectedReceiptAndCurrentService(t *testing.T) {
	ctx := context.Background()
	_, j, m, _ := fixture(disabled, noPipe)
	other := owner
	other.InstallID = strings.Repeat("b", 64)
	r := &record{Version: 1, Phase: claimed, Request: first, binding: owner, Action: enable,
		Before: running, Current: disabled, PipeBefore: inboxPipe, Confirmed: true}
	get := func(who binding, request string) inspection {
		t.Helper()
		result, err := inspect(ctx, who, request, j.read, m)
		if err != nil {
			t.Fatal("could not inspect fixture")
		}
		return result
	}
	base := inspection{Version: 1, Service: disabled, Pipe: "none", Claim: "none"}
	expect(t, get(owner, first), base)
	if err := j.write(r); err != nil {
		t.Fatal(err)
	}
	want := base
	want.Claim, want.Match, want.Confirmed = claimed, true, true
	expect(t, get(owner, first), want)
	want.Match = false
	expect(t, get(owner, ""), want)
	want.Claim, want.Confirmed = "other", false
	expect(t, get(other, first), want)

	m.state.Start = 3
	m.owner = otherPipe
	observed := get(owner, first)
	expect(t, observed.Drift, true)
	expect(t, observed.Pipe, "other")
	expect(t, observed.Service, m.state)
	result, err := json.Marshal(observed)
	if err != nil || bytes.Contains(result, []byte(owner.InstallID)) || bytes.Contains(result, []byte(owner.OwnerSID)) ||
		bytes.Contains(result, []byte(first)) {
		t.Fatal("inspection exposed a binding")
	}

	r.Phase, r.Action, r.Confirmed = released, restore, false
	r.Before, r.Current = disabled, snapshot{Exists: true, Start: 2, Running: true}
	if err := j.write(r); err != nil {
		t.Fatal(err)
	}
	expect(t, get(other, first).Claim, "other")
	expect(t, get(owner, first).Match, true)
	r.Confirmed = true
	if err := j.write(r); err != nil {
		t.Fatal(err)
	}
	foreign := get(other, first)
	expect(t, foreign.Claim, released)
	expect(t, foreign.Match, false)
	expect(t, foreign.Confirmed, true)

	reads := 0
	if _, err := inspect(ctx, owner, first, func() (*record, error) {
		reads++
		if reads == 1 {
			return nil, nil
		}
		return j.read()
	}, m); err == nil {
		t.Fatal("accepted a receipt that changed during inspection")
	}
	if _, err := inspect(ctx, owner, first, func() (*record, error) {
		return nil, errJournal
	}, m); err == nil {
		t.Fatal("treated an inaccessible or untrusted receipt as missing")
	}
}

func TestDirectoryBindingUsesResolvedLocalInstallation(t *testing.T) {
	a, b := t.TempDir(), t.TempDir()
	one, err := InstallationID(a)
	if err != nil || !lowerHex(one, 64) {
		t.Fatal("could not identify a local fixture directory")
	}
	again, err := InstallationID(filepath.Join(a, "."))
	if err != nil || one != again {
		t.Fatal("same local installation did not match")
	}
	two, err := InstallationID(b)
	if err != nil || one == two {
		t.Fatal("unrelated local installations matched")
	}
	if _, err := InstallationID("relative"); err == nil {
		t.Fatal("relative directory accepted")
	}
}
