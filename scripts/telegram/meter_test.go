package fpmeter

import (
	"net"
	"testing"
	"time"
)

func TestTraffic(t *testing.T) {
	for _, back := range []bool{false, true} {
		a, b := net.Pipe()
		name := "u1"
		if back {
			name = "u2"
		}
		s, stop := Track(a, Account{Name: name}, back)
		go func() { b.Write([]byte("abcd")); b.Read(make([]byte, 2)); b.Close() }()
		s.Read(make([]byte, 4))
		s.Write([]byte("ab"))
		v, _ := counters.Load(name)
		c := v.(*Counter)
		if c.Up.Load()+c.Down.Load() != 6 || (c.Up.Load() == 2) != back {
			t.Fatal("traffic accounting")
		}
		s.Close()
		stop()
	}
}
func TestExpired(t *testing.T) {
	if (Account{Name: "u3", Until: time.Now().Unix() - 1}).Valid() {
		t.Fatal("expired user")
	}
	a, b := net.Pipe()
	defer b.Close()
	_, stop := Track(a, Account{Name: "u3", Until: time.Now().Unix() - 1}, true)
	defer stop()
	b.SetReadDeadline(time.Now().Add(time.Second))
	if _, err := b.Read(make([]byte, 1)); err == nil || err.Error() != "EOF" {
		t.Fatal(err)
	}
}
