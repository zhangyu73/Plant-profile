import argparse
import socketserver
import struct

REGISTERS = [100, 2350, 0x4148, 0x0000, 42, 65535]
COILS = [True, False, True, True, False, True, False, False]

class Handler(socketserver.BaseRequestHandler):
    def read_exact(self, size):
        data = b''
        while len(data) < size:
            chunk = self.request.recv(size - len(data))
            if not chunk:
                return None
            data += chunk
        return data

    def handle(self):
        while True:
            header = self.read_exact(7)
            if not header:
                return
            transaction, protocol, length, unit = struct.unpack('>HHHB', header)
            pdu = self.read_exact(length - 1)
            if not pdu or len(pdu) < 5:
                return
            function, start, quantity = struct.unpack('>BHH', pdu[:5])
            if function in (1, 2):
                bits = COILS[start:start + quantity]
                data = bytes(sum((1 << bit) for bit, value in enumerate(bits) if value) for _ in [0])
            elif function in (3, 4):
                values = REGISTERS[start:start + quantity]
                data = b''.join(struct.pack('>H', value & 0xFFFF) for value in values)
            else:
                response_pdu = struct.pack('>BB', function | 0x80, 1)
                response = struct.pack('>HHHB', transaction, protocol, len(response_pdu) + 1, unit) + response_pdu
                self.request.sendall(response)
                continue
            response_pdu = struct.pack('>BB', function, len(data)) + data
            response = struct.pack('>HHHB', transaction, protocol, len(response_pdu) + 1, unit) + response_pdu
            self.request.sendall(response)

class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--host', default='127.0.0.1')
    parser.add_argument('--port', type=int, default=1502)
    args = parser.parse_args()
    with Server((args.host, args.port), Handler) as server:
        print('Modbus simulator listening on %s:%s' % (args.host, args.port), flush=True)
        server.serve_forever()