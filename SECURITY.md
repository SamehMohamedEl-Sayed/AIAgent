# Security policy

## Supported version

Security fixes are made on the `main` branch.

## Report a vulnerability

Please do not open a public issue. Email **samehm903@gmail.com** with:

- what the problem is and what an attacker could do with it
- the steps to reproduce it
- the commit you tested

This project is maintained by one person in spare time, so replies are best effort.

## Before you deploy

- Replace every development default, including the seeded administrator password,
  the JWT signing key and the passwords in `docker/docker-compose.yml`.
- Keep secrets in a secret store, not in `appsettings.json`.
- Read [Security and permissions](docs/source/05-security-and-permissions.md).
