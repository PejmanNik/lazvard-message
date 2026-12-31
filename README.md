Lazvard Message is an AMQP server simulator that is **unofficially** compatible with Azure Service Bus. 

## Setup

### Docker

Create an empty folder and map it to the container for configuration storage. The container will generate a default config file upon its first run. After making any modifications, restart the container.

```bash
docker run -p 5671:5671 -v ./config:/App/config pejmann/lazvard-message

podman run -p 5671:5671 -v ./config:/App/config pejmann/lazvard-message
```

### Manual Build

You need to have .NET 11 installed on your operating system to run this project. You can download it from [here](https://dotnet.microsoft.com/en-us/download).


Since this application is not signed, you may encounter issues running it. The simplest way to run the project is to clone and build it on your operating system:
```
git clone https://github.com/PejmanNik/lazvard-message.git
cd lazvard-message
dotnet run --project ./src/Lazvard.Message.Cli
```

Alternatively, you can download the latest version of Lazvard from the release page. At least on Windows, you will need to manually trust the application in Microsoft's SmartScreen upon the first run.

```
wget -O ./lazvard.zip https://github.com/PejmanNik/lazvard-message/releases/download/v0.3.0/win-x64.zip
```

The application will create a default config file if it's not found on the first run. This config file is in TOML format. Before running Lazvard, you need to define all the queues, topics, and subscriptions in the config file. 

The new Azure SDK supports HTTP transport for local emulators, so HTTPS is no longer required.if you prefer to use HTTPS, you can set `UseHttps` to true in the configuration file. Enabling `UseHttps` requires to have a valid and trusted X.509 certificate (PFX - PKCS #12). You will also need to specify the certificate path and password in the configuration.

With `UseHttps`, remove `UseDevelopmentEmulator=true` from the connection string, as it turns off TLS in the client. The Azure SDK ignores the port of a secure endpoint, so if you don't use the default port (5671), set the `CustomEndpointAddress` client option too.

The log level is `Information` by default. To log every message, for example to debug a problem, set it in the configuration file and restart Lazvard:

```toml
[Server]
LogLevel = "Trace" # Trace, Debug, Information, Warning, Error, Critical or None
```

It's important to note that Lazvard is stateless, meaning that once you close it, all messages and information will be lost.


## Message Sessions

To enable the sessions for a queue or a subscription, set `RequiresSession` in the configuration file:

```toml
[[Queues]]
Name = "orders"
RequiresSession = true

[[Topics]]
Name = "events"

[[Topics.Subscriptions]]
Name = "by-customer"
RequiresSession = true
```

As in Azure Service Bus, only the session receivers and processors can receive from these entities, and every message needs a `SessionId`. A queue rejects a message without it, and a subscription moves it to its dead-letter queue. The non-exclusive sessions are not supported.

## Scheduled Messages

The scheduled messages are supported in the queues and the topics without any configuration, both by scheduling them (`ScheduleMessageAsync`) and by sending them with a `ScheduledEnqueueTime`. As in Azure Service Bus, a scheduled message gets a new sequence number when it's enqueued, so the returned sequence number can only be used to cancel it before that. The scheduled messages of a topic are not visible in its subscriptions until they are enqueued.

## Message Expiration

A message expires when it's not received within its time to live, which starts when the message is enqueued. `TimeToLive` of the queue or the subscription is the default, and also the maximum, of the time to live of its messages. The expired messages are dropped, unless `DeadLetteringOnMessageExpiration` is enabled:

```toml
[[Queues]]
Name = "orders"
TimeToLive = "PT1H" # ISO 8601 duration, the default is 14 days
DeadLetteringOnMessageExpiration = true # the default is false
```

As in Azure Service Bus, a locked message can still be settled after its expiration, but it expires as soon as its lock is released or lost. The deferred messages and the messages in the dead-letter queues don't expire. Unlike Azure Service Bus, which can remove the expired messages later, they are removed on time even if there is no active receiver.

## Different behavior

In addition to the standard AMQP protocol, the simulator's behavior largely relies on reverse engineering the Azure Service Bus client library and test suite. As a result, it is possible to encounter varying behaviors between the simulator and the actual Service Bus. If you come across any inconsistency, please create an issue with a failed test case or at least provide a sample code illustrating the misbehavior.

## Not Included 

While the primary goal of this project is to simulate all Azure Service Bus behaviors and features, there are currently some features that are not included:

- Transactions
- Duplicate detection
- Topic filters and actions
- Autoforwarding


## Etymology

Lazvard (LAZH-vard) is an alternative pronunciation of lazuli in Persian, and lazuli refers to a vivid blue mineral from which the color Azure derives its name.

[Wikipedia](https://en.wikipedia.org/wiki/Azure_(color)): 
> The color azure ultimately takes its name from the intense blue mineral lapis lazuli. Lapis is the Latin word for "stone" and lāzulī is the genitive form of the Medieval Latin lāzulum, which is taken from the Arabic لازورد lāzaward, itself from the Persian لاژورد lāžaward, which is the name of the stone in Persian and also of a place where lapis lazuli was mined




