package worker

import (
	"testing"

	"cercano/source/server/pkg/proto"
)

// A worker must see a handled request as an outcome, not a refusal.
func TestPermissionResponseCarriesHandled(t *testing.T) {
	p := newStreamPermissionRequester(nil)
	ch := make(chan permResult, 1)
	p.pending[1] = ch
	p.deliver(&proto.PermissionResponse{Id: 1, Message: "moved", Handled: true})
	if r := <-ch; !r.handled || r.allow || r.message != "moved" {
		t.Fatalf("%+v", r)
	}
}
