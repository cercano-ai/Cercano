package selfcheck

import (
	"bytes"
	pb "cercano/source/computeruse/gen/development"
	vectors "cercano/source/computeruse/testdata"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"google.golang.org/protobuf/proto"
)

func checkReadiness() error {
	data, err := vectors.Files.ReadFile("readiness-vectors.json")
	if err != nil {
		return err
	}
	var cases []struct {
		Name, Message, SerializedHex string
		Support, Availability        int32
		Ready                        bool
	}
	if err := json.Unmarshal(data, &cases); err != nil {
		return err
	}
	if len(cases) != 10 {
		return fmt.Errorf("missing readiness vectors")
	}
	for _, v := range cases {
		wire, err := hex.DecodeString(v.SerializedHex)
		if err != nil {
			return err
		}
		var expected proto.Message = &pb.ObservationReadiness{Support: pb.ObservationSupport(v.Support), Availability: pb.ObservationAvailability(v.Availability)}
		if v.Message == "ReadinessRequest" {
			expected = &pb.ReadinessRequest{}
		} else if v.Message != "ObservationReadiness" {
			return fmt.Errorf("unknown readiness message")
		}
		decoded := expected.ProtoReflect().Type().New().Interface()
		if err := proto.Unmarshal(wire, decoded); err != nil {
			return err
		}
		ready := false
		if r, ok := decoded.(*pb.ObservationReadiness); ok {
			ready = r.Support == pb.ObservationSupport_OBSERVATION_SUPPORT_SUPPORTED && r.Availability == pb.ObservationAvailability_OBSERVATION_AVAILABILITY_AVAILABLE
		}
		encoded, err := proto.MarshalOptions{Deterministic: true}.Marshal(expected)
		if err != nil || !proto.Equal(expected, decoded) || !bytes.Equal(encoded, wire) || ready != v.Ready {
			return fmt.Errorf("readiness vector mismatch: %s", v.Name)
		}
	}
	return nil
}
