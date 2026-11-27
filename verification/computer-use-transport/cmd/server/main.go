package main

import (
	"context"
	"fmt"
	"google.golang.org/grpc"
	"google.golang.org/grpc/metadata"
	"google.golang.org/grpc/status"
	"os"
	"os/signal"
	"sync/atomic"
	"time"
	pb "transportfixture/gen"
	"transportfixture/local"
)

type server struct {
	pb.UnimplementedProbeServer
	stream contextEnds
	unary  contextEnds
}

func (s *server) Echo(ctx context.Context, p *pb.Packet) (*pb.Packet, error) {
	m, _ := metadata.FromIncomingContext(ctx)
	grpc.SendHeader(ctx, metadata.Pairs("x-fixture", first(m.Get("x-fixture"))))
	return p, nil
}
func first(v []string) string {
	if len(v) == 0 {
		return ""
	}
	return v[0]
}
func (s *server) Events(p *pb.Packet, st grpc.ServerStreamingServer[pb.Packet]) error {
	if p.Nonce == "cancel" {
		defer s.stream.observe(st.Context())
		if err := st.Send(&pb.Packet{Sequence: 1}); err != nil {
			return err
		}
		<-st.Context().Done()
		return status.FromContextError(st.Context().Err()).Err()
	}
	for i := uint32(1); i <= 2; i++ {
		if err := st.Send(&pb.Packet{Sequence: i}); err != nil {
			return err
		}
	}
	return nil
}
func (s *server) Wait(ctx context.Context, p *pb.Packet) (*pb.Packet, error) {
	defer s.unary.observe(ctx)
	<-ctx.Done()
	return nil, status.FromContextError(ctx.Err()).Err()
}
func (s *server) Stats(context.Context, *pb.Packet) (*pb.Observations, error) {
	return &pb.Observations{Stream: s.stream.snapshot(), Unary: s.unary.snapshot()}, nil
}

type contextEnds struct {
	canceled       atomic.Uint32
	deadline       atomic.Uint32
	other          atomic.Uint32
	beforeDeadline atomic.Uint32
}

func (o *contextEnds) observe(ctx context.Context) {
	switch ctx.Err() {
	case context.Canceled:
		if deadline, ok := ctx.Deadline(); ok && time.Now().Before(deadline) {
			o.beforeDeadline.Add(1)
		}
		o.canceled.Add(1)
	case context.DeadlineExceeded:
		o.deadline.Add(1)
	default:
		o.other.Add(1)
	}
}
func (o *contextEnds) snapshot() *pb.ContextEnds {
	return &pb.ContextEnds{Canceled: o.canceled.Load(), DeadlineExceeded: o.deadline.Load(), Other: o.other.Load(), CanceledBeforeDeadline: o.beforeDeadline.Load()}
}
func main() {
	if len(os.Args) != 2 {
		panic("endpoint required")
	}
	l, err := local.Listen(os.Args[1])
	if err != nil {
		panic(err)
	}
	g := grpc.NewServer()
	pb.RegisterProbeServer(g, &server{})
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	go func() {
		select {
		case <-ctx.Done():
		case <-time.After(60 * time.Second):
		}
		g.Stop()
	}()
	fmt.Println("READY transport-only")
	if err := g.Serve(l); err != nil {
		panic(err)
	}
}
