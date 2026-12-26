package selfcheck

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"fmt"

	pb "cercano/source/computeruse/gen/development"
	vectors "cercano/source/computeruse/testdata"
	"google.golang.org/protobuf/proto"
)

// These are local semantic checks, not authentication or a broker handler.
func validOperationID(id []byte) bool {
	return len(id) == 32 && !bytes.Equal(id, make([]byte, 32))
}
func validObservation(m proto.Message) bool {
	switch v := m.(type) {
	case *pb.ObserveRequest:
		return validOperationID(v.OperationId)
	case *pb.OperationRequest:
		return validOperationID(v.OperationId)
	case *pb.OperationStatus:
		return v.Status >= pb.ObservationStatus_OBSERVATION_STATUS_ADMITTED && v.Status <= pb.ObservationStatus_OBSERVATION_STATUS_EXPIRED
	case *pb.ObservationPayload, *pb.OperationReceipt:
		return true
	default:
		return false
	}
}
func checkObservation() error {
	data, err := vectors.Files.ReadFile("observation-vectors.json")
	if err != nil {
		return err
	}
	var cases []struct {
		Name, Message, SerializedHex, OperationIdHex, Target, EnvelopeHex string
		Status                                                            int32
		Valid                                                             bool
	}
	if err := json.Unmarshal(data, &cases); err != nil {
		return err
	}
	if len(cases) != 22 {
		return fmt.Errorf("missing observation vectors")
	}
	for _, v := range cases {
		wire, err := hex.DecodeString(v.SerializedHex)
		if err != nil {
			return err
		}
		id, err := hex.DecodeString(v.OperationIdHex)
		if err != nil {
			return err
		}
		envelope, err := hex.DecodeString(v.EnvelopeHex)
		if err != nil {
			return err
		}
		var expected proto.Message
		switch v.Message {
		case "ObserveRequest":
			expected = &pb.ObserveRequest{OperationId: id, Target: v.Target}
		case "OperationRequest":
			expected = &pb.OperationRequest{OperationId: id}
		case "OperationStatus":
			expected = &pb.OperationStatus{Status: pb.ObservationStatus(v.Status)}
		case "ObservationPayload":
			expected = &pb.ObservationPayload{Envelope: envelope}
		case "OperationReceipt":
			expected = &pb.OperationReceipt{}
		default:
			return fmt.Errorf("unknown vector message %s", v.Message)
		}
		decoded := expected.ProtoReflect().Type().New().Interface()
		if err := proto.Unmarshal(wire, decoded); err != nil {
			return fmt.Errorf("%s: %w", v.Name, err)
		}
		if !proto.Equal(decoded, expected) || validObservation(decoded) != v.Valid {
			return fmt.Errorf("%s: fields/semantic validation mismatch", v.Name)
		}
		// Encode independently constructed fields, not just the decoded object.
		encoded, err := proto.MarshalOptions{Deterministic: true}.Marshal(expected)
		if err != nil || !bytes.Equal(encoded, wire) {
			return fmt.Errorf("%s: canonical encoding mismatch", v.Name)
		}
	}
	svc := pb.File_cercano_computeruse_development_broker_proto.Services().ByName("DevelopmentObservationService")
	names := []string{"Observe", "GetStatus", "Fetch", "Acknowledge", "Cancel", "GetReadiness"}
	inputs := []string{"ObserveRequest", "OperationRequest", "OperationRequest", "OperationRequest", "OperationRequest", "ReadinessRequest"}
	outputs := []string{"OperationStatus", "OperationStatus", "ObservationPayload", "OperationReceipt", "OperationReceipt", "ObservationReadiness"}
	grpc := pb.DevelopmentObservationService_ServiceDesc
	if svc == nil || svc.Methods().Len() != 6 || grpc.ServiceName != "cercano.computeruse.development.DevelopmentObservationService" || len(grpc.Methods) != 6 || len(grpc.Streams) != 0 {
		return fmt.Errorf("observation service descriptor mismatch")
	}
	for i, name := range names {
		m := svc.Methods().Get(i)
		if string(m.Name()) != name || string(m.Input().Name()) != inputs[i] || string(m.Output().Name()) != outputs[i] || m.IsStreamingClient() || m.IsStreamingServer() || grpc.Methods[i].MethodName != name {
			return fmt.Errorf("descriptor mismatch: %s", name)
		}
	}
	return checkReadiness()
}
