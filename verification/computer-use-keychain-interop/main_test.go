package main

import "testing"

type fake struct {
	ui                              byte
	data                            [32]byte
	exists                          bool
	fault                           string
	adds, deletes, reads, sets, ops int
}

func (f *fake) getUI() (byte, int) {
	if f.fault == "save" {
		return 1, -1
	}
	if f.fault == "verify" && f.sets == 1 {
		return 1, 0
	}
	if f.fault == "restore-verify" && f.sets == 2 {
		return 0, 0
	}
	return f.ui, 0
}
func (f *fake) setUI(v byte) int {
	f.sets++
	if f.fault == "disable" && f.sets == 1 {
		return -1
	}
	if f.fault == "restore" && f.sets == 2 {
		return -1
	}
	f.ui = v
	return 0
}
func (f *fake) op(op int, v [32]byte) int {
	f.ops++
	if f.ui != 0 {
		panic("store operation with interaction enabled")
	}
	switch op {
	case 0:
		if f.fault == "presence-denied" {
			return -25293
		}
		if f.exists || f.fault == "collision" {
			return 0
		}
		return missing
	case 1:
		f.adds++
		if f.fault == "duplicate" {
			return -25299
		}
		if f.fault == "add-denied" {
			return -25293
		}
		f.exists = true
		f.data = v
		return 0
	case 2:
		f.reads++
		if f.fault == "read-denied" {
			return -25293
		}
		if !f.exists {
			return missing
		}
		if f.data != v {
			return 1
		}
		return 0
	case 3:
		f.deletes++
		if f.fault == "delete-denied" {
			return -25308
		}
		f.exists = false
		return 0
	}
	panic("unsupported operation")
}
func TestLifecycle(t *testing.T) {
	for _, fault := range []string{"", "collision", "presence-denied", "duplicate", "add-denied", "read-denied", "peer-denied", "wrong-update", "delete-denied", "save", "disable", "verify", "restore", "restore-verify"} {
		t.Run(fault, func(t *testing.T) {
			f := &fake{ui: 1, fault: fault}
			a, b := [32]byte{1}, [32]byte{2}
			ok := guarded(f, func() bool {
				return lifecycle(f, a, b, func() bool {
					if fault == "peer-denied" {
						return false
					}
					if fault != "wrong-update" {
						f.data = b
					}
					return true
				})
			})
			if ok != (fault == "") {
				t.Fatal("wrong result")
			}
			unowned := fault == "collision" || fault == "presence-denied" || fault == "duplicate" || fault == "add-denied" || fault == "save" || fault == "disable" || fault == "verify"
			if unowned && f.deletes != 0 {
				t.Fatal("unowned cleanup")
			}
			if !unowned && f.deletes != 1 {
				t.Fatal("owned delete count")
			}
			if f.adds > 1 {
				t.Fatal("retried add")
			}
			if (fault == "save" || fault == "disable" || fault == "verify") && f.ops != 0 {
				t.Fatal("store touched without no-UI verification")
			}
			if fault != "restore" && f.ui != 1 {
				t.Fatal("interaction not restored")
			}
			if f.exists != (fault == "delete-denied") {
				t.Fatal("residual mismatch")
			}
		})
	}
}
func TestSelectors(t *testing.T) {
	s := "cercano.computeruse-interop.service.11111111-1111-4111-8111-111111111111"
	a := "cercano.computeruse-interop.account.22222222-2222-4222-8222-222222222222"
	if !valid(s, a) {
		t.Fatal("valid rejected")
	}
	for _, pair := range [][2]string{{"", a}, {s, ""}, {s, s}, {s + "\n", a}, {"cercano", a}, {s, a + "*"}} {
		if valid(pair[0], pair[1]) {
			t.Fatal("unsafe selector")
		}
	}
	if value(s, a, "first") == value(s, a, "second") {
		t.Fatal("phase separation")
	}
}
