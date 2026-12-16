# Alerta: apareceu pedido na fila de erros → alarme do CloudWatch → tópico SNS → e-mail (se configurado).
# SNS é "publicar/assinar": quem publica não sabe quem recebe (e-mail, outra fila, função, Slack...).

resource "aws_sns_topic" "alertas" {
  name              = "${var.prefixo}-ingestao-alertas"
  kms_master_key_id = "alias/aws/sns" # cifrado em repouso com a chave gerenciada da AWS
}

resource "aws_sns_topic_subscription" "email" {
  count     = var.email_alertas == "" ? 0 : 1
  topic_arn = aws_sns_topic.alertas.arn
  protocol  = "email" # a AWS manda um e-mail de confirmação antes de valer
  endpoint  = var.email_alertas
}

resource "aws_cloudwatch_metric_alarm" "erros" {
  count               = var.alarme ? 1 : 0
  alarm_name          = "${var.prefixo}-ingestao-erros"
  alarm_description   = "Pedido de indexação na fila de erros: veja o tipo do erro no painel e reenvie."
  namespace           = "AWS/SQS"
  metric_name         = "ApproximateNumberOfMessagesVisible"
  dimensions          = { QueueName = aws_sqs_queue.erros.name }
  statistic           = "Maximum"
  period              = 300
  evaluation_periods  = 1
  comparison_operator = "GreaterThanThreshold"
  threshold           = 0
  treat_missing_data  = "notBreaching"
  alarm_actions       = [aws_sns_topic.alertas.arn]
  ok_actions          = [aws_sns_topic.alertas.arn]
}
