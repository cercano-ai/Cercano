package localauth

import (
	"context"
	"net"
	"testing"
	"time"
)

func TestCancellationDuringHandshake(t *testing.T) {
	for _, role := range []Role{Client, Server} {
		c := credentials(t, role)
		c.Timeout = time.Second
		a, b := net.Pipe()
		ctx, cancel := context.WithCancel(context.Background())
		done := make(chan error, 1)
		go func() {
			var err error
			if role == Client {
				_, err = ClientHandshake(ctx, a, c, c.LocalPin)
			} else {
				_, err = ServerHandshake(ctx, a, c, enrolled(c))
			}
			done <- err
		}()
		time.AfterFunc(10*time.Millisecond, cancel)
		select {
		case err := <-done:
			if err != ErrHandshake {
				t.Fatalf("unredacted cancellation: %v", err)
			}
		case <-time.After(500 * time.Millisecond):
			t.Fatal("cancellation did not interrupt I/O")
		}
		b.Close()
		cancel()
	}
}

func TestSuccessTransfersOwnershipAndClearsDeadline(t *testing.T) {
	s, c := credentials(t, Server), credentials(t, Client)
	a, b := net.Pipe()
	defer a.Close()
	defer b.Close()
	done := make(chan error, 1)
	go func() {
		conn, err := ServerHandshake(context.Background(), a, s, enrolled(c))
		if err == nil {
			_, err = conn.Write([]byte{42})
		}
		done <- err
	}()
	conn, err := ClientHandshake(context.Background(), b, c, s.LocalPin)
	if err != nil {
		t.Fatal(err)
	}
	// Wait beyond the original handshake deadline before application I/O.
	time.Sleep(c.Timeout + 10*time.Millisecond)
	buf := make([]byte, 1)
	if _, err := conn.Read(buf); err != nil || buf[0] != 42 {
		t.Fatalf("ownership/deadline: %v", err)
	}
	if err := <-done; err != nil {
		t.Fatal(err)
	}
}
