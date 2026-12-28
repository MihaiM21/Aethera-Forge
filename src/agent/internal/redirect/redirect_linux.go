//go:build linux

package redirect

import (
	"fmt"
	"net/netip"
	"time"

	"github.com/google/nftables"
	"github.com/google/nftables/binaryutil"
	"github.com/google/nftables/expr"
	"golang.org/x/sys/unix"
)

const (
	tableName = "aethera_takeover"
	holdName  = "aethera_takeover_hold"
)

func on(target netip.Addr, ports []uint16, ttl time.Duration) error {
	if !target.Is4() {
		return fmt.Errorf("an IPv4 address is needed, not %s", target)
	}
	if err := off(); err != nil {
		return err
	}
	c, err := nftables.New()
	if err != nil {
		return fmt.Errorf("%w: %v", ErrUnsupported, err)
	}
	elements := make([]nftables.SetElement, len(ports))
	for i, p := range ports {
		elements[i] = nftables.SetElement{Key: binaryutil.BigEndian.PutUint16(p), Timeout: ttl}
	}
	portSet := func(t *nftables.Table) (*nftables.Set, error) {
		s := &nftables.Set{Table: t, Name: "ports", KeyType: nftables.TypeInetService, HasTimeout: true, Timeout: ttl}
		return s, c.AddSet(s, elements)
	}

	nat := c.AddTable(&nftables.Table{Family: nftables.TableFamilyIPv4, Name: tableName})
	set, err := portSet(nat)
	if err != nil {
		return err
	}
	before := nftables.ChainPriorityRef(*nftables.ChainPriorityNATDest - 10) // ahead of Docker's own rule for the port
	dnat := []expr.Any{
		// Addressed to this host: traffic between containers passes the same hook and must not be touched.
		&expr.Fib{Register: 1, FlagDADDR: true, ResultADDRTYPE: true},
		&expr.Cmp{Op: expr.CmpOpEq, Register: 1, Data: binaryutil.NativeEndian.PutUint32(unix.RTN_LOCAL)},
	}
	dnat = append(dnat, tcpPorts(set)...)
	dnat = append(dnat,
		&expr.Immediate{Register: 1, Data: target.AsSlice()},
		&expr.NAT{Type: expr.NATTypeDestNAT, Family: unix.NFPROTO_IPV4, RegAddrMin: 1},
	)
	incoming := c.AddChain(&nftables.Chain{Name: "incoming", Table: nat, Type: nftables.ChainTypeNAT, Hooknum: nftables.ChainHookPrerouting, Priority: before})
	c.AddRule(&nftables.Rule{Table: nat, Chain: incoming, Exprs: dnat})
	// Programs on this host that use its public address. Loopback cannot be sent to a container.
	local := c.AddChain(&nftables.Chain{Name: "local", Table: nat, Type: nftables.ChainTypeNAT, Hooknum: nftables.ChainHookOutput, Priority: before})
	c.AddRule(&nftables.Rule{Table: nat, Chain: local, Exprs: append([]expr.Any{
		&expr.Payload{DestRegister: 1, Base: expr.PayloadBaseNetworkHeader, Offset: 16, Len: 1},
		&expr.Cmp{Op: expr.CmpOpNeq, Register: 1, Data: []byte{127}},
	}, dnat...)})

	hold := c.AddTable(&nftables.Table{Family: nftables.TableFamilyINet, Name: holdName})
	if set, err = portSet(hold); err != nil {
		return err
	}
	input := c.AddChain(&nftables.Chain{Name: "input", Table: hold, Type: nftables.ChainTypeFilter, Hooknum: nftables.ChainHookInput, Priority: nftables.ChainPriorityFilter})
	c.AddRule(&nftables.Rule{Table: hold, Chain: input, Exprs: append(tcpPorts(set),
		// SYN without ACK: the first packet of a connection.
		&expr.Payload{DestRegister: 1, Base: expr.PayloadBaseTransportHeader, Offset: 13, Len: 1},
		&expr.Bitwise{SourceRegister: 1, DestRegister: 1, Len: 1, Mask: []byte{0x12}, Xor: []byte{0}},
		&expr.Cmp{Op: expr.CmpOpEq, Register: 1, Data: []byte{0x02}},
		&expr.Verdict{Kind: expr.VerdictDrop},
	)})
	if err := c.Flush(); err != nil {
		return fmt.Errorf("%w: %v", ErrUnsupported, err)
	}
	return nil
}

// tcpPorts matches TCP to a port of the set.
func tcpPorts(set *nftables.Set) []expr.Any {
	return []expr.Any{
		&expr.Meta{Key: expr.MetaKeyL4PROTO, Register: 1},
		&expr.Cmp{Op: expr.CmpOpEq, Register: 1, Data: []byte{unix.IPPROTO_TCP}},
		&expr.Payload{DestRegister: 1, Base: expr.PayloadBaseTransportHeader, Offset: 2, Len: 2},
		&expr.Lookup{SourceRegister: 1, SetName: set.Name, SetID: set.ID},
	}
}

func off() error {
	c, err := nftables.New()
	if err != nil {
		return fmt.Errorf("%w: %v", ErrUnsupported, err)
	}
	tables, err := c.ListTables()
	if err != nil {
		return fmt.Errorf("%w: %v", ErrUnsupported, err)
	}
	for _, t := range tables {
		if t.Name == tableName || t.Name == holdName {
			c.DelTable(t)
		}
	}
	return c.Flush()
}
