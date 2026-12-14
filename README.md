# Altinn Storage

## Build status

[![Storage build status](https://dev.azure.com/brreg/altinn-studio/_apis/build/status/altinn-platform/storage-master?label=platform/storage)](https://dev.azure.com/brreg/altinn-studio/_build/latest?definitionId=30)

## Getting Started

These instructions will get you a copy of the storage component up and running on your machine for development and testing purposes.

### Prerequisites

- [.NET 11.0 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- Newest [Git](https://git-scm.com/downloads)
- A code editor - we like [Visual Studio Code](https://code.visualstudio.com/download)
  - Also install [recommended extensions](https://code.visualstudio.com/docs/editor/extension-marketplace#_workspace-recommended-extensions) (e.g. [C#](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp))
- Infrastructure
  - [Podman](https://podman.io/) or another container tool such as Docker Desktop
  - [PostgreSQL](https://www.postgresql.org/download/)
  - [pgAdmin](https://www.pgadmin.org/download/)
  - Automatically setup using `docker compose up -d`

### Manually setting up PostgreSQL

Ensure that both PostgreSQL and pgAdmin have been installed and start pgAdmin.
If you installed prerequisite infrastructure through `docker compose`, you can skip to the next section.

In pgAdmin

- Create database _storagedb_
- Create the following users with password: _Password_ (see privileges in parentheses)
  - platform_storage_admin (superuser, canlogin)
  - platform_storage (canlogin)
- Create schema _storage_ in storagedb with owner _platform_storage_admin_

A more detailed description of the database setup is available in [our developer handbook](https://docs.altinn.studio/en/community/contributing/handbook/postgres/)

### Setting up PostgreSQL with docker compose

Comment out the marked lines in Dockerfile and docker-compose.yml and run the services in docker-compose.

### Cloning the application

Clone [Altinn Storage repo](https://github.com/Altinn/altinn-storage) and navigate to the folder.

```bash
git clone https://github.com/Altinn/altinn-storage
cd altinn-storage
```

### Run tests

The tests start their own PostgreSQL and Azurite containers through [Testcontainers](https://dotnet.testcontainers.org/), so they only need a running Docker or Podman. Every test run starts from an empty database, and the containers are removed when the run ends. Azurite serves HTTPS, as Azure Storage does, with a certificate the tests create for the run and trust. They don't use the containers from `docker compose`.

With Podman, Testcontainers needs the Podman socket in `DOCKER_HOST`:

- Linux (rootless): run `systemctl --user enable --now podman.socket` and `export DOCKER_HOST=unix://$XDG_RUNTIME_DIR/podman/podman.sock`.
- macOS: Podman runs in a virtual machine. Run `podman machine start` and `export DOCKER_HOST=unix://$(podman machine inspect --format '{{.ConnectionInfo.PodmanSocket.Path}}')`.

If Testcontainers' cleanup container (Ryuk) can't run on your setup, `export TESTCONTAINERS_RYUK_DISABLED=true` and remove leftover containers yourself.

You can run the tests by executing the following command.

```bash
dotnet test Altinn.Platform.Storage.slnx
```

### Running the application in a docker container

- Start Altinn Storage docker container run the command

Using podman:
  ```cmd
  podman compose up -d --build
  ```

Using docker:
  ```cmd
  docker compose up -d --build
  ```

- To stop the container running Altinn Storage run the command

Using podman:
  ```cmd
  podman compose stop
  ```

Using docker:
  ```cmd
  docker compose stop
  ```

### Running the application with .NET

The Storage components can be run locally when developing/debugging. Follow the install steps above if this has not already been done.

- Navigate to _src/Storage_, and build and run the code from there, or run the solution using you selected code editor

  ```cmd
  cd src/Storage
  dotnet run
  ```

The storage solution is now available locally at http://localhost:5010/.
To access swagger use http://localhost:5010/swagger.

## Loading instances in controllers

Controllers get an instance through `IAuthorization` (`GetAuthorizedInstance`, `GetAuthorizedInstanceForCurrentTask`, `GetAuthorizedInstanceForDataElement` or `GetAuthorizedInstanceForNewData`), which checks the API scopes of the token and the caller's access in Altinn Authorization. An endpoint with its own access rule loads the instance with `IInstanceRepository.GetOne`, checks the scopes with `IAuthorization.AuthorizeScopes`, which also answers 404 for a missing instance, and then applies its own rule. `GetOne` checks nothing.

- The instance guid identifies the instance. The instance owner's party id in a route is not used to load or authorize an instance, or to build links or responses. Altinn Authorization is asked with the instance's own party. Three places still compare it: the instance lock endpoints answer 404 for an instance of another party, instance events `Post` checks that the `instanceId` in its body names the instance in the route, party included, and `ProcessController.GetForAuth` answers only for the instance's own party, because Altinn Authorization takes the resource party from the instance id it asks about.
- A missing instance is answered with 404 and a caller without access with 403. The 404 is decided without asking Altinn Authorization. Instance ids can't be guessed, so it only tells a caller that an id it already has is not deleted yet, and the Dialogporten sync adapter treats a 404 as a deleted instance.
- The API scopes, including the ones an app defines in `apiScopes`, are checked before Altinn Authorization is asked. The 403 for a missing scope lists the scopes that give access, even though an app's own scopes name the app: whether the id exists is not hidden either.
- Each call passes the endpoint's API scope level, `ScopeAccess.Read` or `Write`, which is a property of the endpoint and independent of the XACML action (`GetAuthorizedInstanceForNewData` always requires Write): `UpdateReadStatus` is Read, and instance events, locks, presentation texts, data values and substatus are Write. `ScopeAccess.Excluded` skips the scope check, with a comment at the call site that says why. The `ScopeCheckTests.Enforce_InstanceEndpoints_ScopeLevels` snapshot lists the level each endpoint enforces.
- `DataController`'s endpoints for a single data element load the instance with `GetAuthorizedInstanceForDataElement`, or `GetAuthorizedInstanceForNewData` to create one. They ask Altinn Authorization about "read" or "write" and the action the data type requires (`actionRequiredToRead` or `actionRequiredToWrite`) in one request, and both are needed.
- Before changing an instance with the repository's write methods, get it through `IAuthorization`.
- `GetInstancesFromQuery` doesn't authorize the instances it returns. An endpoint that searches must authorize the caller and the results itself: instance search filters the results, and messagebox search is limited to the sync adapter.
- These endpoints load with `GetOne` and apply their own rule: process next (`PutProcess` and `PutInstanceAndEvents`, after the version checks), `UpdateSubstatus` (the app that owns the instance), the instance lock endpoints (the route's party, then the current task or the lock token) and `DataController.GetBlobVersion` (the app that owns the instance).
- Only these other endpoints use `GetOne` directly. Most are not called on behalf of a party: `CleanupController`, `ContentOnDemandController`, `MigrationController`, `StudioInstancesController`, and `ProcessController.GetForAuth`, which Altinn Authorization calls to read the process state it bases its decisions on. `MessageBoxInstancesController.GetMessageBoxInstance` is called for end users through API Management, and authorizes the instance as a messagebox instance itself.

## Git blame
This repo has had a few commits that changes lots of files in insignificant ways (csharpier and file-scoped namespaces), that changed a lot of lines so if you keep seeing the same huge commit in git blame, we recommend the following command in the root of the repo.

```bash
git config blame.ignoreRevsFile .git-blame-ignore-revs
```
