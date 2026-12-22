using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Payments.Models;
using Coflnet.Payments.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Payments.Controllers;

/// <summary>
/// The payment attempts of a buyer and why they failed, for the page the buyer returns to from a checkout.
/// </summary>
public partial class TopUpController
{
    /// <summary>
    /// The latest payment attempts of a user (last 30 days, newest first). Attempts that were just started are left out until
    /// they were abandoned (24 hours), then they read as expired. Provider error codes are never part of the answer.
    /// </summary>
    /// <param name="userId">The user whose attempts to list</param>
    /// <param name="limit">How many to return, 1 to 20</param>
    [HttpGet("attempts/u/{userId}", Name = "topUpAttemptsUUserIdGet")]
    [ProducesResponseType(typeof(List<PaymentAttemptStatus>), 200)]
    public async Task<ActionResult<List<PaymentAttemptStatus>>> GetPaymentAttempts(string userId, [FromQuery] int limit = 10)
    {
        return Ok(await attempts.Recent(userId, limit));
    }

    /// <summary>
    /// One payment attempt of a user by the id of its checkout (Stripe session, PayPal order or subscription, CoinGate order),
    /// also while it is still started. Another user's attempt is reported as not found.
    /// </summary>
    /// <param name="userId">The user the attempt belongs to</param>
    /// <param name="reference">The id of the checkout (for Stripe the <c>session_id</c> of the success url)</param>
    [HttpGet("attempts/u/{userId}/{reference}", Name = "topUpAttemptsUUserIdReferenceGet")]
    [ProducesResponseType(typeof(PaymentAttemptStatus), 200)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<PaymentAttemptStatus>> GetPaymentAttempt(string userId, string reference)
    {
        var attempt = await attempts.Get(userId, reference);
        if (attempt == null)
            return NotFound();
        return Ok(attempt);
    }
}
