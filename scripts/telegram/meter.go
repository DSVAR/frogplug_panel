package fpmeter

import (
	"encoding/json"
	"net"
	"os"
	"sync"
	"sync/atomic"
	"time"
)

// Each daemon owns a separate, root-only directory. Counters survive restarts.
type Account struct {
	Name, Secret string
	Until        int64
}

func (a Account) Valid() bool { return a.Name != "" && (a.Until == 0 || time.Now().Unix() < a.Until) }

type Count struct{ Up, Down int64 }
type Counter struct{ Up, Down atomic.Int64 }

var accounts []Account
var counters sync.Map
var dir = os.Getenv("FP_TELEGRAM")

func Enabled() bool       { return dir != "" }
func Accounts() []Account { return accounts }
func init() {
	if !Enabled() {
		return
	}
	data, err := os.ReadFile(dir + "/users.json")
	if err != nil || json.Unmarshal(data, &accounts) != nil || len(accounts) == 0 {
		panic("invalid FrogPlug Telegram account list")
	}
	path := dir + "/totals.json"
	data, err = os.ReadFile(path)
	if err == nil {
		var rows map[string]Count
		if json.Unmarshal(data, &rows) != nil {
			panic("invalid Telegram totals")
		}
		for k, v := range rows {
			c := &Counter{}
			c.Up.Store(v.Up)
			c.Down.Store(v.Down)
			counters.Store(k, c)
		}
	} else if !os.IsNotExist(err) {
		panic("Telegram totals unavailable")
	}
	go func() {
		for range time.Tick(time.Second) {
			rows := map[string]Count{}
			counters.Range(func(k, v any) bool {
				c := v.(*Counter)
				rows[k.(string)] = Count{c.Up.Load(), c.Down.Load()}
				return true
			})
			b, _ := json.Marshal(rows)
			if os.WriteFile(path+".tmp", b, 0600) == nil {
				_ = os.Rename(path+".tmp", path)
			}
		}
	}()
}

type Stream struct {
	net.Conn
	upload, download *atomic.Int64
}

func (c Stream) Read(b []byte) (int, error) {
	n, e := c.Conn.Read(b)
	c.upload.Add(int64(n))
	return n, e
}
func (c Stream) Write(b []byte) (int, error) {
	n, e := c.Conn.Write(b)
	c.download.Add(int64(n))
	return n, e
}
func (c Stream) CloseRead() error {
	if h, ok := c.Conn.(interface{ CloseRead() error }); ok {
		return h.CloseRead()
	}
	return c.Close()
}
func (c Stream) CloseWrite() error {
	if h, ok := c.Conn.(interface{ CloseWrite() error }); ok {
		return h.CloseWrite()
	}
	return c.Close()
}
func Track(conn net.Conn, a Account, backend bool) (Stream, func()) {
	v, _ := counters.LoadOrStore(a.Name, &Counter{})
	c := v.(*Counter)
	s := Stream{conn, &c.Up, &c.Down}
	if backend {
		s.upload, s.download = s.download, s.upload
	}
	if a.Until == 0 {
		return s, func() {}
	}
	t := time.AfterFunc(time.Until(time.Unix(a.Until, 0)), func() { _ = conn.Close() })
	return s, func() { t.Stop() }
}
