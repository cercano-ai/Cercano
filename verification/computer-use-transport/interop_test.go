package transportfixture_test

import (
	"bytes"
	"context"
	"crypto/sha256"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"testing"
	"time"

	"google.golang.org/grpc"
	"google.golang.org/grpc/codes"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"google.golang.org/protobuf/proto"
	pb "transportfixture/gen"
	"transportfixture/local"
)

func TestNativeInterop(t *testing.T) {
	if runtime.GOOS != "darwin" && runtime.GOOS != "windows" {
		t.Skip("unsupported fixture OS")
	}
	ctx, cancel := context.WithTimeout(context.Background(), 50*time.Second)
	defer cancel()
	dir, err := os.MkdirTemp(".cache/tmp", "probe-")
	if err != nil {
		t.Fatal(err)
	}
	defer os.RemoveAll(dir)
	endpoint := filepath.Join(dir, "echo.sock")
	if runtime.GOOS == "windows" {
		endpoint = `\\.\pipe\transport-fixture-` + fmt.Sprint(os.Getpid(), time.Now().UnixNano())
	}
	serverPath := ".artifacts/server"
	if runtime.GOOS == "windows" {
		serverPath = ".artifacts/server-windows-amd64.exe"
	}
	cmd := exec.CommandContext(ctx, serverPath, endpoint)
	var log bytes.Buffer
	cmd.Stdout = &log
	cmd.Stderr = &log
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() { _ = cmd.Process.Kill(); _ = cmd.Wait(); t.Log(log.String()) }()
	dial := func(ep string) (*grpc.ClientConn, error) {
		return grpc.NewClient("passthrough:///fixture", grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithContextDialer(func(c context.Context, _ string) (net.Conn, error) { return local.Dial(c, ep) }))
	}
	conn, err := dial(endpoint)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	client := pb.NewProbeClient(conn)
	for {
		attempt, done := context.WithTimeout(ctx, 200*time.Millisecond)
		_, err = client.Echo(attempt, &pb.Packet{})
		done()
		if err == nil {
			break
		}
		select {
		case <-ctx.Done():
			t.Fatal("startup", err)
		case <-time.After(50 * time.Millisecond):
		}
	}
	dotnet := exec.CommandContext(ctx, "dotnet", "dotnet/bin/Release/net10.0/Consumer.dll", endpoint)
	negative := os.Getenv("TRANSPORT_FIXTURE_NEGATIVE") == "1"
	if negative {
		dotnet.Args = append(dotnet.Args, "--suppress-stream-cancel")
	}
	var output bytes.Buffer
	dotnet.Stdout = &output
	dotnet.Stderr = &output
	if err := dotnet.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() {
		if dotnet.ProcessState == nil {
			_ = dotnet.Process.Kill()
			_ = dotnet.Wait()
		}
	}()
	payload := make([]byte, 256*1024)
	for i := range payload {
		payload[i] = byte((i*31 + 7) % 256)
	}
	packet := &pb.Packet{Payload: payload, Nonce: "fixed-nonce", CaptureId: "synthetic-only", Width: 640, Height: 480, Scale: 2, CoordinateFrame: "fixture-pixels"}
	rpc, done := context.WithTimeout(metadata.NewOutgoingContext(ctx, metadata.Pairs("x-fixture", "go")), 5*time.Second)
	var headers metadata.MD
	got, err := client.Echo(rpc, packet, grpc.Header(&headers))
	done()
	if err != nil {
		t.Fatal(err)
	}
	if !proto.Equal(got, packet) || headers.Get("x-fixture")[0] != "go" {
		t.Fatal("echo mismatch")
	}
	rpc, done = context.WithTimeout(ctx, 5*time.Second)
	stream, err := client.Events(rpc, &pb.Packet{})
	if err != nil {
		t.Fatal(err)
	}
	for i := uint32(1); i <= 2; i++ {
		event, err := stream.Recv()
		if err != nil || event.Sequence != i {
			t.Fatal("stream", event, err)
		}
	}
	if _, err := stream.Recv(); err != io.EOF {
		t.Fatal(err)
	}
	done()
	missing, err := dial(endpoint + "-absent")
	if err != nil {
		t.Fatal(err)
	}
	defer missing.Close()
	rpc, done = context.WithTimeout(ctx, 500*time.Millisecond)
	_, err = pb.NewProbeClient(missing).Echo(rpc, packet)
	done()
	if status.Code(err) != codes.Unavailable && status.Code(err) != codes.DeadlineExceeded {
		t.Fatal("absent endpoint", err)
	}
	err = dotnet.Wait()
	if negative {
		if err == nil || !bytes.Contains(output.Bytes(), []byte("prompt stream cancellation not observed before deadline")) {
			t.Fatalf("negative probe did not reject missing cancellation: %v\n%s", err, output.String())
		}
		t.Log("PASS negative regression: suppressed stream cancellation rejected promptly, before stream deadline")
		return
	}
	if err != nil {
		t.Fatalf(".NET: %v\n%s", err, output.String())
	}
	t.Log(output.String())
	t.Logf("PASS Go: exact echo+RPC metadata, ordered stream, absent endpoint; payload SHA256=%x", sha256.Sum256(payload))
}
