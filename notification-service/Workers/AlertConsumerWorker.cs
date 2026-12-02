using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using NotificationService.Hubs;
using NotificationService.Models;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace NotificationService.Workers;

public sealed class AlertConsumerWorker : BackgroundService
{
    private readonly IHubContext<AlertHub> _hubContext;
    private readonly ILogger<AlertConsumerWorker> _logger;
    private readonly ConnectionFactory _connectionFactory;
    private readonly string _exchangeName;
    private readonly string _routingKey;
    private readonly string _queueName;
    private readonly JsonSerializerOptions _jsonOptions;

    private IConnection? _connection;
    private IModel? _channel;

    public AlertConsumerWorker(
        IConfiguration configuration,
        IHubContext<AlertHub> hubContext,
        ILogger<AlertConsumerWorker> logger)
    {
        _hubContext = hubContext;
        _logger = logger;

        var rabbitSection = configuration.GetSection("RabbitMq");

        _connectionFactory = new ConnectionFactory
        {
            HostName = rabbitSection["HostName"] ?? "localhost",
            Port = int.TryParse(rabbitSection["Port"], out var port) ? port : 5672,
            UserName = rabbitSection["UserName"] ?? "guest",
            Password = rabbitSection["Password"] ?? "guest",
            VirtualHost = rabbitSection["VirtualHost"] ?? "/",
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = true,
            NetworkRecoveryInterval = TimeSpan.FromSeconds(5)
        };

        _exchangeName = rabbitSection["AlertsExchange"] ?? "iot.alerts.exchange";
        _routingKey = rabbitSection["AlertsRoutingKey"] ?? "sensor.alert";
        _queueName = rabbitSection["AlertsQueue"] ?? "alerts.queue";

        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Vòng lặp kết nối bền bỉ: chờ RabbitMQ sẵn sàng khi khởi chạy bằng Docker Compose
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                ConnectAndStartConsuming(stoppingToken);
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Chưa thể kết nối RabbitMQ tại {Host}:{Port}. Thử lại sau 5 giây...",
                    _connectionFactory.HostName,
                    _connectionFactory.Port);

                CleanupConnection();
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        // Giữ BackgroundService hoạt động cho đến khi ứng dụng nhận tín hiệu dừng
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("AlertConsumerWorker đang dừng hoạt động...");
        }
    }

    private void ConnectAndStartConsuming(CancellationToken stoppingToken)
    {
        _connection = _connectionFactory.CreateConnection("notification-service-consumer");
        _channel = _connection.CreateModel();

        // Khai báo Direct Exchange và Durable Queue khớp với Monitor Worker (Java)
        _channel.ExchangeDeclare(
            exchange: _exchangeName,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false);

        _channel.QueueDeclare(
            queue: _queueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        _channel.QueueBind(
            queue: _queueName,
            exchange: _exchangeName,
            routingKey: _routingKey);

        // Giới hạn số lượng tin nhắn xử lý đồng thời chưa ACK
        _channel.BasicQos(prefetchSize: 0, prefetchCount: 10, global: false);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.Received += async (_, eventArgs) =>
        {
            await HandleAlertMessageAsync(eventArgs, stoppingToken);
        };

        _channel.BasicConsume(
            queue: _queueName,
            autoAck: false,
            consumer: consumer);

        _logger.LogInformation(
            "NotificationService đã kết nối RabbitMQ và đang lắng nghe cảnh báo tại queue '{Queue}'.",
            _queueName);
    }

    private async Task HandleAlertMessageAsync(
        BasicDeliverEventArgs eventArgs,
        CancellationToken stoppingToken)
    {
        if (_channel is null || !_channel.IsOpen)
        {
            return;
        }

        var rawJson = Encoding.UTF8.GetString(eventArgs.Body.ToArray());

        try
        {
            var alert = JsonSerializer.Deserialize<AlertMessage>(rawJson, _jsonOptions);

            if (alert is null)
            {
                _logger.LogWarning("Nhận được bản tin cảnh báo rỗng hoặc sai cấu trúc: {Payload}", rawJson);
                _channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: false);
                return;
            }

            // Đẩy cảnh báo realtime tới toàn bộ Dashboard Client đang mở kết nối SignalR
            await _hubContext.Clients.All.SendAsync("ReceiveAlert", alert, stoppingToken);

            _logger.LogWarning(
                "[REALTIME ALERT] Đã gửi cảnh báo [{SensorType}] {SensorName} ({Location}): {Value} {Unit} > Ngưỡng {Threshold} {Unit}",
                alert.SensorType,
                alert.SensorName,
                alert.Location,
                alert.Value,
                alert.Unit,
                alert.Threshold,
                alert.Unit);

            _channel.BasicAck(eventArgs.DeliveryTag, multiple: false);
        }
        catch (JsonException jsonEx)
        {
            // Bản tin lỗi định dạng JSON -> loại bỏ khỏi queue để tránh lặp vô hạn
            _logger.LogError(jsonEx, "Lỗi phân tích JSON từ alerts.queue: {Payload}", rawJson);
            _channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: false);
        }
        catch (Exception ex)
        {
            // Lỗi tạm thời khi đẩy SignalR -> trả lại queue để thử xử lý lại
            _logger.LogError(ex, "Lỗi khi phát cảnh báo realtime tới Dashboard Client.");
            _channel.BasicNack(eventArgs.DeliveryTag, multiple: false, requeue: true);
        }
    }

    private void CleanupConnection()
    {
        try
        {
            _channel?.Close();
            _channel?.Dispose();
        }
        catch
        {
            // Bỏ qua lỗi khi đóng channel đã ngắt kết nối
        }
        finally
        {
            _channel = null;
        }

        try
        {
            _connection?.Close();
            _connection?.Dispose();
        }
        catch
        {
            // Bỏ qua lỗi khi đóng connection đã ngắt kết nối
        }
        finally
        {
            _connection = null;
        }
    }

    public override void Dispose()
    {
        CleanupConnection();
        base.Dispose();
    }
}