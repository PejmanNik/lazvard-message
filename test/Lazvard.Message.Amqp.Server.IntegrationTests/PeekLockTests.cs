using Microsoft.Extensions.Time.Testing;

namespace Lazvard.Message.Amqp.Server.IntegrationTests
{
    [Collection(ManualTimeCollection.Collection)]
    public class ReceiveAndDeleteTests
    {
        private readonly ServiceBusClient client;
        private readonly FakeTimeProvider time;

        public ReceiveAndDeleteTests(ManualTimeFixture fixture)
        {
            client = fixture.Client;
            time = fixture.Time;
        }

        [Fact]
        public async Task ReceiveAndDelete_CompleteRightAway_DonNotReceiveItAgain()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1", new ServiceBusReceiverOptions
            {
                ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete
            });
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            time.Advance(TimeSpan.FromMilliseconds(1500));

            await using var receiver2 = client.CreateReceiver("Topic1", "Subscription1", new ServiceBusReceiverOptions
            {
                ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete
            });
            var messages2 = await receiver2.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(300));
            Assert.Empty(messages2);
        }

        [Fact]
        public async Task ReceiveAndDelete_DeferMessage_ThrowInvalidOperationException()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1", new ServiceBusReceiverOptions
            {
                ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete
            });
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => receiver1.DeferMessageAsync(messages1[0]));
        }
    }


    [Collection(ManualTimeCollection.Collection)]
    public class PeekLockTests
    {
        private readonly ServiceBusClient client;
        private readonly FakeTimeProvider time;

        public PeekLockTests(ManualTimeFixture fixture)
        {
            client = fixture.Client;
            time = fixture.Time;
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_MessageNotCompleted_ReleaseAfterLockDuration()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1");
            var messages1 = await receiver1.ReceiveMessagesAsync(1);

            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            // still locked fro receiver1
            await using var receiver2 = client.CreateReceiver("Topic1", "Subscription1");
            var messages2 = await receiver2.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(300));
            Assert.Empty(messages2);

            // the message lock is released
            time.Advance(TimeSpan.FromSeconds(1));
            var messages3 = await receiver2.ReceiveMessagesAsync(1);
            await receiver2.CompleteMessageAsync(messages3[0]);

            Assert.Single(messages3);
            Assert.Equal(messageBody, messages3[0].Body.ToString());
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_CompleteAfterLockDuration_ThrowServiceBusException()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1");
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            time.Advance(TimeSpan.FromMilliseconds(1500));

            await Assert.ThrowsAnyAsync<ServiceBusException>(() => receiver1.CompleteMessageAsync(messages1[0]));

            // maintain server state
            var messages2 = await receiver1.ReceiveMessagesAsync(1);
            await receiver1.CompleteMessageAsync(messages2[0]);
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_RenewLockAfterLockDuration_ThrowServiceBusException()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver = client.CreateReceiver("Topic1", "Subscription1");
            var messages1 = await receiver.ReceiveMessagesAsync(1);
            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            time.Advance(TimeSpan.FromMilliseconds(1500));

            await Assert.ThrowsAnyAsync<ServiceBusException>(() => receiver.RenewMessageLockAsync(messages1[0]));

            // maintain server state
            var messages2 = await receiver.ReceiveMessagesAsync(1);
            await receiver.CompleteMessageAsync(messages2[0]);
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_RenewLock_KeepMessageLocke()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1");
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            //still locked fro receiver1
            await using var receiver2 = client.CreateReceiver("Topic1", "Subscription1");
            var messages2 = await receiver2.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(400));
            Assert.Empty(messages2);

            // longer than the lock duration in total
            time.Advance(TimeSpan.FromMilliseconds(600));
            await receiver1.RenewMessageLockAsync(messages1[0]);
            time.Advance(TimeSpan.FromMilliseconds(600));

            var messages3 = await receiver2.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(400));
            Assert.Empty(messages3);

            await receiver1.CompleteMessageAsync(messages1[0]);
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_DeferMessage_DonNotReceiveItAgain()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1");
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);
            Assert.Equal(messageBody, messages1[0].Body.ToString());

            await receiver1.DeferMessageAsync(messages1[0]);

            // it will not delivered again
            await using var receiver2 = client.CreateReceiver("Topic1", "Subscription1");
            var messages2 = await receiver2.ReceiveMessagesAsync(1, TimeSpan.FromMilliseconds(300));
            Assert.Empty(messages2);

            // unless use peek - maintain server state
            var deferredMessage = await receiver1.ReceiveDeferredMessageAsync(messages1[0].SequenceNumber);
            await receiver1.CompleteMessageAsync(deferredMessage);
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_DeadLetterMessage_MoveItToDeadLetter()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1");
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);

            await receiver1.DeadLetterMessageAsync(messages1[0]);

            await using var dlReceiver = client.CreateReceiver("Topic1", "Subscription1", new ServiceBusReceiverOptions
            {
                SubQueue = SubQueue.DeadLetter,
                ReceiveMode = ServiceBusReceiveMode.ReceiveAndDelete
            });
            var messages2 = await dlReceiver.ReceiveMessagesAsync(1);
            Assert.Single(messages2);
            Assert.Equal(messageBody, messages2[0].Body.ToString());
        }

        [Fact]
        public async Task ReceiveMessagesInPeekLock_AbandonMessage_ReleaseTheMessage()
        {
            var messageBody = "Test message 1";
            await using var sender = client.CreateSender("Topic1");
            await sender.SendMessageAsync(new ServiceBusMessage(messageBody));

            await using var receiver1 = client.CreateReceiver("Topic1", "Subscription1", new() { PrefetchCount = 0, Identifier = "C1" });
            var messages1 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages1);

            await receiver1.AbandonMessageAsync(messages1[0]);

            // maintain server state
            var messages2 = await receiver1.ReceiveMessagesAsync(1);
            Assert.Single(messages2);
            await receiver1.CompleteMessageAsync(messages2[0]);
        }
    }
}
