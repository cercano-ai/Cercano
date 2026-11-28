// Package identity handles diagnostic metadata, never authentication or authority.
package identity

import (
	"errors"

	"cercano/source/computeruse/contract"
	pb "cercano/source/computeruse/gen/development"
	sources "cercano/source/computeruse/proto"
)

const Format = "cercano-contract-source-v1"
const BuildIdentity = "development-scaffold"

// Expected computes diagnostics from the complete embedded source closure.
// It is not an authenticated broker identity or semantic compatibility claim.
func Expected() (*pb.DevelopmentIdentity, error) {
	text, err := sources.Files.ReadFile(sources.Broker)
	if err != nil {
		return nil, err
	}
	digest, err := contract.Fingerprint([]contract.Source{{Name: sources.Broker, Text: string(text)}})
	if err != nil {
		return nil, err
	}
	return &pb.DevelopmentIdentity{FingerprintFormat: Format, SourceBundleSha256: digest, BuildIdentity: BuildIdentity}, nil
}

// Validate rejects stale source metadata only. Success grants no authority and
// does not create or validate an attachment. Build identity remains diagnostic.
func Validate(peer *pb.DevelopmentIdentity, expected string) error {
	if peer == nil || peer.FingerprintFormat != Format || len(expected) != 64 || peer.SourceBundleSha256 != expected {
		return errors.New("development source identity mismatch (not authentication)")
	}
	for _, c := range expected {
		if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f') {
			return errors.New("invalid expected SHA256")
		}
	}
	return nil
}
