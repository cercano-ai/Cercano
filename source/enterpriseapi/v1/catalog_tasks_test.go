package v1_test

import (
	"bytes"
	"encoding/json"
	"testing"

	"github.com/bryancostanich/Cercano/source/enterpriseapi/catalog"
	"github.com/bryancostanich/Cercano/source/enterpriseapi/conformance"
	v1 "github.com/bryancostanich/Cercano/source/enterpriseapi/v1"
)

// Every task the published catalog offers to policy editors must be a task
// key the validator accepts; otherwise a catalog-derived policy is rejected.
func TestCatalogTasksAccepted(t *testing.T) {
	var doc struct {
		Tasks []struct {
			ID string `json:"id"`
		} `json:"tasks"`
	}
	if err := json.Unmarshal(catalog.JSON(), &doc); err != nil {
		t.Fatal(err)
	}
	if len(doc.Tasks) == 0 {
		t.Fatal("catalog lists no tasks")
	}
	base := conformance.Cases()[0]
	for _, task := range doc.Tasks {
		t.Run(task.ID, func(t *testing.T) {
			data := bytes.Replace(base.Payload, []byte(`"task": "chat"`), []byte(`"task": "`+task.ID+`"`), 1)
			p, err := v1.DecodePolicy(data)
			if err == nil {
				err = p.Validate(base.Scope, base.Now)
			}
			if err != nil {
				t.Fatalf("catalog task %q rejected: %v", task.ID, err)
			}
		})
	}
}
