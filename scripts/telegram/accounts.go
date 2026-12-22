package mtglib

import (
	"bytes"
	"errors"
	"github.com/9seconds/mtg/v2/fpmeter"
	"github.com/9seconds/mtg/v2/mtglib/internal/tls/fake"
	"io"
	"net"
)

type savedHello struct {
	net.Conn
	r io.Reader
}

func (c savedHello) Read(b []byte) (int, error) { return c.r.Read(b) }

// The first attempt records exactly one upstream handshake. Other users
// authenticate against that same buffer without consuming more network data.
func (p *Proxy) userHello(ctx *streamContext, rewind *connRewind) (*fake.ClientHello, error) {
	ctx.userSecret = p.secret
	if !fpmeter.Enabled() {
		return fake.ReadClientHello(rewind, p.secret.Key[:], p.secret.Host, p.tolerateTimeSkewness)
	}
	var input net.Conn = rewind
	for _, a := range fpmeter.Accounts() {
		if !a.Valid() {
			continue
		}
		var candidate Secret
		if candidate.Set(a.Secret) != nil || candidate.Host != p.secret.Host {
			continue
		}
		hello, err := fake.ReadClientHello(input, candidate.Key[:], candidate.Host, p.tolerateTimeSkewness)
		if err == nil {
			ctx.userSecret = candidate
			ctx.account = a
			return hello, nil
		}
		if rewind.buf.Len() == 0 || rewind.buf.Len() > 65536 {
			break
		}
		input = savedHello{rewind, bytes.NewReader(rewind.buf.Bytes())}
	}
	return nil, errors.New("no active Telegram account")
}
