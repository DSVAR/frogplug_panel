// Connectivity only. No account authorization, session storage or messages.
// Build in gotd/td at 633c5173a929c0b1b63b18f8d79dd1c6ba0bb599.
package main

import (
	"bytes"
	"crypto/rand"
	"encoding/binary"
	"encoding/hex"
	"fmt"
	"github.com/gotd/td/bin"
	"github.com/gotd/td/mtproxy"
	"github.com/gotd/td/mtproxy/obfuscator"
	"github.com/gotd/td/proto/codec"
	"net"
	"os"
	"time"
)

func fail(stage string) { fmt.Println(stage, "failed"); os.Exit(1) }
func main() {
	var text string
	fmt.Scan(&text)
	raw, err := hex.DecodeString(text)
	if err != nil {
		fail("input")
	}
	sec, err := mtproxy.ParseSecret(raw)
	if err != nil {
		fail("secret")
	}
	c, err := net.DialTimeout("tcp", os.Args[1], 5*time.Second)
	if err != nil {
		fail("tcp")
	}
	defer c.Close()
	c.SetDeadline(time.Now().Add(8 * time.Second))
	o := obfuscator.FakeTLS(rand.Reader, c)
	if sec.Type != mtproxy.TLS {
		o = obfuscator.Obfuscated2(rand.Reader, c)
	}
	if o.Handshake(codec.PaddedIntermediateClientStart, 2, sec) != nil {
		fail("handshake")
	}
	msg := make([]byte, 40)
	binary.LittleEndian.PutUint64(msg[8:], uint64(time.Now().Unix())<<32|uint64(time.Now().Nanosecond())*4)
	binary.LittleEndian.PutUint32(msg[16:], 20)
	binary.LittleEndian.PutUint32(msg[20:], 0xbe7e8ef1)
	rand.Read(msg[24:])
	transport := codec.PaddedIntermediate{}
	if transport.Write(o, &bin.Buffer{Buf: msg}) != nil {
		fail("send")
	}
	b := &bin.Buffer{}
	if transport.Read(o, b) != nil {
		fail("receive")
	}
	if len(b.Buf) < 40 || !bytes.Equal(b.Buf[24:40], msg[24:]) {
		fail("response")
	}
	fmt.Println("Telegram DC2 reply OK")
}
