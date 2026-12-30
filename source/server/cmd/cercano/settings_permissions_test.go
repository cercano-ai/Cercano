package main

import (
	"context"
	"testing"

	"cercano/source/server/pkg/proto"
	"google.golang.org/grpc/metadata"
	"google.golang.org/protobuf/reflect/protoreflect"
)

// The limited development host must describe exactly the UpdateConfig fields that
// it admits. Every field is tried, so a new setting cannot be advertised wrongly.
func TestLimitedHostAdvertisesTheSettingsItAdmits(t *testing.T) {
	o, auth := developmentProductionFixture(t)
	srv, cleanup, err := newProductionDevelopmentHostWithDependencies(context.Background(), o, auth, enabledDevelopmentFakes(t, developmentProductionDependencies{}))
	if cleanup != nil {
		defer cleanup.Wait(context.Background())
	}
	if err != nil {
		t.Fatal(err)
	}
	owner, err := srv.Retain(context.Background(), "permissions")
	if err != nil {
		t.Fatal(err)
	}
	bound := metadata.NewIncomingContext(context.Background(), metadata.Pairs("cercano-host-instance", owner.Host, "cercano-conversation-id", owner.Conversation, "cercano-ownership-epoch", owner.Epoch, "cercano-terminal-attachment", "permissions-terminal"))
	config, err := srv.GetConfig(bound, &proto.GetConfigRequest{})
	if err != nil {
		t.Fatal(err)
	}
	values := map[protoreflect.Name]string{"tool_loop_max_iterations": "17", "elide_tool_results": "true", "lossy_tool_elision": "true"}
	permissions := config.ProtoReflect().Descriptor().Fields().ByName("edit_permissions")
	advertised := map[string]bool{}
	if permissions != nil && config.ProtoReflect().Has(permissions) {
		message := config.ProtoReflect().Get(permissions).Message()
		if message.Get(message.Descriptor().Fields().ByName("all_fields")).Bool() {
			t.Fatal("limited host claims that every setting is editable")
		}
		list := message.Get(message.Descriptor().Fields().ByName("editable_fields")).List()
		for i := range list.Len() {
			advertised[list.Get(i).String()] = true
		}
	}
	fields := (&proto.UpdateConfigRequest{}).ProtoReflect().Descriptor().Fields()
	for i := range fields.Len() {
		field := fields.Get(i)
		value, known := values[field.Name()]
		if !known {
			value = "true"
		}
		patch := &proto.UpdateConfigRequest{}
		patch.ProtoReflect().Set(field, protoreflect.ValueOfString(value))
		reply, err := srv.UpdateConfig(bound, patch)
		admitted := err == nil && reply.GetSuccess()
		if admitted != advertised[string(field.Name())] {
			t.Errorf("%s: admitted=%v advertised=%v (%v)", field.Name(), admitted, advertised[string(field.Name())], err)
		}
	}
	if err := srv.ReleaseRetained(context.Background(), owner, nil); err != nil {
		t.Fatal(err)
	}
	if err := srv.RetireCoexistence(context.Background()); err != nil {
		t.Fatal(err)
	}
}
