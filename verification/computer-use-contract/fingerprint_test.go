package contractfixture

import (
	"encoding/json"
	"os"
	"reflect"
	"testing"
)

func TestVectors(t *testing.T) {
	data, err := os.ReadFile("vectors.json")
	if err != nil {
		t.Fatal(err)
	}
	var vectors []struct {
		Name, Digest string
		Sources      []Source
	}
	if err := json.Unmarshal(data, &vectors); err != nil {
		t.Fatal(err)
	}
	if len(vectors) < 3 {
		t.Fatal("missing vectors")
	}
	for _, v := range vectors {
		t.Run(v.Name, func(t *testing.T) {
			if v.Name == "transport-probe" {
				live, err := os.ReadFile("../computer-use-transport/proto/echo.proto")
				if err != nil {
					t.Fatal(err)
				}
				if len(v.Sources) != 1 || v.Sources[0].Text != string(live) {
					t.Fatal("transport schema drift: explicitly review/update snapshot")
				}
			}
			original := append([]Source(nil), v.Sources...)
			got, err := Fingerprint(v.Sources)
			if err != nil || got != v.Digest {
				t.Fatalf("got %q, %v; want %q", got, err, v.Digest)
			}
			if !reflect.DeepEqual(original, v.Sources) {
				t.Fatal("mutated caller's bundle")
			}
			for i, j := 0, len(v.Sources)-1; i < j; i, j = i+1, j-1 {
				v.Sources[i], v.Sources[j] = v.Sources[j], v.Sources[i]
			}
			got, err = Fingerprint(v.Sources)
			if err != nil || got != v.Digest {
				t.Fatal("order changed fingerprint")
			}
		})
	}
}
func TestReject(t *testing.T) {
	for _, name := range []string{"../a.proto", "/a.proto", `a\b.proto`, "a//b.proto", "a.proto\n", "é.proto"} {
		if _, err := Fingerprint([]Source{{Name: name}}); err == nil {
			t.Errorf("accepted %q", name)
		}
	}
	for _, sources := range [][]Source{nil, {{Name: "a.proto"}, {Name: "a.proto"}}, {{Name: "a.proto", Text: string([]byte{255})}}} {
		if _, err := Fingerprint(sources); err == nil {
			t.Error("accepted invalid bundle")
		}
	}
}
func TestChanges(t *testing.T) {
	base := Source{Name: "a.proto", Text: "message A {}"}
	want, _ := Fingerprint([]Source{base})
	for _, changed := range []Source{{Name: base.Name, Text: base.Text + "\n"}, {Name: "b.proto", Text: base.Text}, {Name: base.Name, Text: "message B {}"}} {
		got, err := Fingerprint([]Source{changed})
		if err != nil || got == want {
			t.Fatal("drift not detected")
		}
	}
	// Length framing prevents concatenation ambiguity.
	a, _ := Fingerprint([]Source{{Name: "a.proto", Text: "bc"}, {Name: "b.proto", Text: "d"}})
	b, _ := Fingerprint([]Source{{Name: "a.proto", Text: "b"}, {Name: "b.proto", Text: "cd"}})
	if a == b {
		t.Fatal("ambiguous framing")
	}
}
