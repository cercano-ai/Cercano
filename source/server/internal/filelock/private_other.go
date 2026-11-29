//go:build !darwin && !linux

package filelock

import "errors"

// PrivateAuthority fails closed where the Google ownership/rename policy has
// not been implemented and tested. In particular Windows mode bits do not
// establish DACL ownership or replacement safety. Ordinary TryLock is unchanged.
type PrivateAuthority struct{}

func NewPrivateAuthority(string) (*PrivateAuthority, error) {
	return nil, errors.New("Google private lock authority unsupported on this platform")
}
func (*PrivateAuthority) TryLock(string) (func(), bool, error) {
	return nil, false, errors.New("Google private lock authority unsupported on this platform")
}

func (*PrivateAuthority) Validate() error { return errors.New("private authority unsupported") }
