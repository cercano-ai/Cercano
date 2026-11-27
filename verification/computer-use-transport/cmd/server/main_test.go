package main

import (
	"context"
	"net"
	"testing"
	"time"

	"google.golang.org/grpc"
	"google.golang.org/grpc/credentials/insecure"
	"google.golang.org/grpc/test/bufconn"
	pb "transportfixture/gen"
)

// Deliberately omit explicit stream cancellation: only its deadline ends it.
func TestSuppressedCancellationCannotPassPromptGate(t *testing.T) {
	l := bufconn.Listen(1024 * 1024)
	g := grpc.NewServer()
	pb.RegisterProbeServer(g, &server{})
	go g.Serve(l)
	defer g.Stop()
	conn, err := grpc.NewClient("passthrough:///probe", grpc.WithTransportCredentials(insecure.NewCredentials()), grpc.WithContextDialer(func(context.Context, string) (net.Conn, error) { return l.Dial() }))
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	c := pb.NewProbeClient(conn)
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	streamCtx, stop := context.WithTimeout(ctx, 100*time.Millisecond)
	defer stop()
	stream, err := c.Events(streamCtx, &pb.Packet{Nonce: "cancel"})
	if err != nil {
		t.Fatal(err)
	}
	if _, err = stream.Recv(); err != nil {
		t.Fatal(err)
	}
	// Sample before expiry: the new prompt gate cannot accept this stream.
	time.Sleep(30 * time.Millisecond)
	early, err := c.Stats(ctx, &pb.Packet{})
	if err != nil {
		t.Fatal(err)
	}
	if early.Stream.CanceledBeforeDeadline != 0 || early.Stream.Canceled != 0 {
		t.Fatal("missing cancellation passed prompt gate", early)
	}
	_, _ = stream.Recv()
	waitCtx, done := context.WithTimeout(ctx, 30*time.Millisecond)
	_, _ = c.Wait(waitCtx, &pb.Packet{})
	done()
	for {
		stats, err := c.Stats(ctx, &pb.Packet{})
		if err != nil {
			t.Fatal(err)
		}
		total := stats.Stream.Canceled + stats.Stream.DeadlineExceeded + stats.Stream.Other + stats.Unary.Canceled + stats.Unary.DeadlineExceeded + stats.Unary.Other
		if total >= 2 {
			if stats.Stream.Canceled+stats.Stream.DeadlineExceeded != 1 || stats.Unary.Canceled+stats.Unary.DeadlineExceeded != 1 {
				t.Fatal("unexpected reasons", stats)
			}
			t.Logf("Legacy aggregate would accept %d ends; prompt gate rejected before expiry. Actual reasons: %v", total, stats)
			break
		}
		select {
		case <-ctx.Done():
			t.Fatal(ctx.Err())
		case <-time.After(time.Millisecond):
		}
	}
}
