// Package selfcheck exercises local serialization and metadata only. No IPC.
package selfcheck

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"strings"

	"cercano/source/computeruse/contract"
	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/identity"
	vectors "cercano/source/computeruse/testdata"
	"google.golang.org/protobuf/proto"
)

func Run() error {
	if err := checkObservation(); err != nil {
		return err
	}
	data, err := vectors.Files.ReadFile("fingerprint-vectors.json")
	if err != nil {
		return err
	}
	var cases []struct {
		Name, Digest string
		Sources      []contract.Source
	}
	if err := json.Unmarshal(data, &cases); err != nil {
		return err
	}
	if len(cases) != 3 {
		return fmt.Errorf("missing fingerprint vectors")
	}
	for _, v := range cases {
		got, err := contract.Fingerprint(v.Sources)
		if err != nil || got != v.Digest {
			return fmt.Errorf("fingerprint vector %s: %s %v", v.Name, got, err)
		}
	}
	data, err = vectors.Files.ReadFile("identity.json")
	if err != nil {
		return err
	}
	var vector struct{ FingerprintFormat, SourceBundleSha256, BuildIdentity, SerializedHex string }
	if err = json.Unmarshal(data, &vector); err != nil {
		return err
	}
	wire, err := hex.DecodeString(vector.SerializedHex)
	if err != nil {
		return err
	}
	var peer pb.DevelopmentIdentity
	if err := proto.Unmarshal(wire, &peer); err != nil {
		return err
	}
	expected, err := identity.Expected()
	if err != nil {
		return err
	}
	if peer.FingerprintFormat != vector.FingerprintFormat || peer.SourceBundleSha256 != vector.SourceBundleSha256 || peer.BuildIdentity != vector.BuildIdentity || !proto.Equal(&peer, expected) {
		return fmt.Errorf("identity vector/source mismatch")
	}
	encoded, err := proto.MarshalOptions{Deterministic: true}.Marshal(&peer)
	if err != nil || !bytes.Equal(encoded, wire) {
		return fmt.Errorf("wire roundtrip mismatch: %v", err)
	}
	if err := identity.Validate(&peer, expected.SourceBundleSha256); err != nil {
		return err
	}
	for _, changed := range []*pb.DevelopmentIdentity{nil, {}, {FingerprintFormat: "unknown", SourceBundleSha256: expected.SourceBundleSha256}, {FingerprintFormat: identity.Format, SourceBundleSha256: strings.Repeat("0", 64)}} {
		if identity.Validate(changed, expected.SourceBundleSha256) == nil {
			return fmt.Errorf("accepted mismatched identity")
		}
	}
	// Invalid local expectations and uppercase hashes must not pass either.
	for _, digest := range []string{"", "xyz", strings.Repeat("A", 64)} {
		if identity.Validate(&pb.DevelopmentIdentity{FingerprintFormat: identity.Format, SourceBundleSha256: digest}, digest) == nil {
			return fmt.Errorf("accepted invalid digest")
		}
	}
	// Diagnostic build labels are intentionally not authorization/compatibility.
	peer.BuildIdentity = "another-build"
	return identity.Validate(&peer, expected.SourceBundleSha256)
}
