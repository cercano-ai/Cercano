package selfcheck

import "testing"

func TestSharedVectors(t *testing.T) {
	if err := Run(); err != nil {
		t.Fatal(err)
	}
}
