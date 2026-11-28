// Package contract implements non-authorizing development source identity.
// Promoted from verification/computer-use-contract/fingerprint.go; encoding unchanged.
package contract

import (
	"crypto/sha256"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"hash"
	"regexp"
	"sort"
	"unicode/utf8"
)

type Source struct{ Name, Text string }

var namePattern = regexp.MustCompile(`^[A-Za-z0-9_-]+(/[A-Za-z0-9_-]+)*\.proto$`)

// Fingerprint hashes a complete, explicitly supplied source bundle. It does not
// resolve imports, read files, normalize text, or verify generated bindings.
func Fingerprint(sources []Source) (string, error) {
	if len(sources) == 0 {
		return "", errors.New("empty contract bundle")
	}
	ordered := append([]Source(nil), sources...)
	sort.Slice(ordered, func(i, j int) bool { return ordered[i].Name < ordered[j].Name })
	h := sha256.New()
	h.Write([]byte("cercano-contract-source-v1\x00"))
	number(h, uint64(len(ordered)))
	for i, s := range ordered {
		if !namePattern.MatchString(s.Name) || !utf8.ValidString(s.Text) || (i > 0 && ordered[i-1].Name == s.Name) {
			return "", errors.New("invalid or duplicate contract path")
		}
		number(h, uint64(len(s.Name)))
		h.Write([]byte(s.Name))
		number(h, uint64(len(s.Text)))
		h.Write([]byte(s.Text))
	}
	return hex.EncodeToString(h.Sum(nil)), nil
}
func number(h hash.Hash, n uint64) {
	var b [8]byte
	binary.BigEndian.PutUint64(b[:], n)
	h.Write(b[:])
}
