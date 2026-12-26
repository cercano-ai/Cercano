package service

import (
	"bytes"
	"context"
	"errors"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"

	pb "cercano/source/computeruse/gen/development"
	"cercano/source/computeruse/internal/broker"
	"google.golang.org/grpc"
)

// Test-only transport: every server has a fixed resolver, never wire-selected identity.
func TestDotNetObservationUnixInterop(t *testing.T) {
	dll := os.Getenv("COMPUTERUSE_INTEROP_DLL")
	if dll == "" {
		t.Skip("explicit offline interop gate requires COMPUTERUSE_INTEROP_DLL")
	}
	if !filepath.IsAbs(dll) {
		t.Fatal("DLL must be absolute")
	}
	if _, err := os.Stat(dll); err != nil {
		t.Fatal(err)
	}
	dotnet := os.Getenv("COMPUTERUSE_INTEROP_DOTNET")
	if dotnet == "" {
		t.Fatal("preinstalled dotnet required")
	}
	dir, err := os.MkdirTemp("/tmp", "cu-i-")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if err := os.RemoveAll(dir); err != nil {
			t.Error(err)
		}
	})
	var normal, waiting, failed atomic.Int32
	late := make(chan struct{})
	_, core, attachment := setupReadiness(t, func(ctx context.Context, r broker.Request) ([]byte, error) {
		switch r.Target {
		case "wait":
			waiting.Add(1)
			<-ctx.Done()
			defer close(late)
			return []byte("late-secret"), nil
		case "error":
			failed.Add(1)
			return nil, errors.New("backend-secret")
		default:
			normal.Add(1)
			return []byte{0, 1, 2, 127, 128, 255}, nil
		}
	}, 32, time.Minute, readinessFunc(func() (pb.ObservationSupport, pb.ObservationAvailability, error) { return 1, 1, nil }))
	paths := []string{}
	for i, resolver := range []AttachmentResolver{
		func(context.Context) (*broker.Attachment, error) { return attachment, nil },
		func(context.Context) (*broker.Attachment, error) { return nil, ErrUnauthenticated },
		func(context.Context) (*broker.Attachment, error) { return nil, ErrDenied },
		func(context.Context) (*broker.Attachment, error) { return nil, errors.New("resolver-secret") },
	} {
		path := filepath.Join(dir, string(rune('a'+i)))
		listener, e := net.Listen("unix", path)
		if e != nil {
			t.Fatal(e)
		}
		if e = os.Chmod(path, 0600); e != nil {
			listener.Close()
			t.Fatal(e)
		}
		adapter, e := New(core, resolver, Config{MaxTargetBytes: 16})
		if e != nil {
			listener.Close()
			t.Fatal(e)
		}
		server := grpc.NewServer(grpc.MaxRecvMsgSize(4096), grpc.MaxSendMsgSize(4096))
		pb.RegisterDevelopmentObservationServiceServer(server, adapter)
		done := make(chan error, 1)
		go func() { done <- server.Serve(listener) }()
		t.Cleanup(func() {
			stopped := make(chan struct{})
			go func() { server.Stop(); listener.Close(); close(stopped) }()
			select {
			case <-stopped:
			case <-time.After(3 * time.Second):
				t.Error("server Stop timeout")
			}
			select {
			case e := <-done:
				if e != nil && !errors.Is(e, grpc.ErrServerStopped) && !errors.Is(e, net.ErrClosed) {
					t.Error(e)
				}
			case <-time.After(3 * time.Second):
				t.Error("Serve timeout")
			}
		})
		paths = append(paths, path)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 40*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, dotnet, append([]string{dll}, append(paths, filepath.Join(dir, "absent"))...)...)
	cmd.WaitDelay = 3 * time.Second
	var output bytes.Buffer
	cmd.Stdout = &output
	cmd.Stderr = &output
	if e := cmd.Run(); e != nil {
		t.Fatalf(".NET: %v\n%s", e, output.String())
	}
	t.Log(output.String())
	select {
	case <-late:
	case <-time.After(time.Second):
		t.Fatal("backend cancellation not observed")
	}
	if normal.Load() != 1 || waiting.Load() != 1 || failed.Load() != 1 {
		t.Fatalf("backend counts: %d %d %d", normal.Load(), waiting.Load(), failed.Load())
	}
}
