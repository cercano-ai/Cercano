"""Deliberate import-time DNS attempt; guard must stop it BEFORE resolution."""
import socket
socket.getaddrinfo("contract.invalid", 443)
